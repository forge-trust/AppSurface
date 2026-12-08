using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using ValidatorProgram = ForgeTrust.AppSurface.Evidence.Validation.Program;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidenceNamedPlanTests
{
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
        Assert.Same(full, named.Profile);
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
        Assert.Same(scoped, path.Profile);
        Assert.Null(path.RequestedProfileId);
        Assert.Equal("source", Assert.Single(path.MatchedRuleIds));
        var docsPlan = _planner.ResolveProfile(policy, "docs");
        Assert.Same(docs, docsPlan.Profile);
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

        var planProperties = planShape.GetProperty("properties");
        Assert.Contains(planShape.GetProperty("required").EnumerateArray(),
            property => property.GetString() == "RequestedProfileId");
        Assert.False(planProperties.TryGetProperty("PatchSha256", out _));
        Assert.Equal(0, planProperties.GetProperty("ChangedPaths").GetProperty("maxItems").GetInt32());
        Assert.Equal(0, planProperties.GetProperty("MatchedRuleIds").GetProperty("maxItems").GetInt32());
        Assert.Equal(plan.DiffDigest, planProperties.GetProperty("DiffDigest").GetProperty("const").GetString());
        Assert.False(manifestShape.GetProperty("properties").TryGetProperty("RequestedProfileId", out _));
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
        Assert.Equal("integer", executionProperties.GetProperty("Parallelism").GetProperty("type").GetString());
        Assert.False(executionProperties.GetProperty("Parallelism").TryGetProperty("minimum", out _));
        Assert.False(executionProperties.GetProperty("Parallelism").TryGetProperty("maximum", out _));
        Assert.True(executionProperties.GetProperty("CooperativeChildLifetime").GetProperty("const").GetBoolean());

        var producerShape = definitions.GetProperty("Producer");
        var producerProperties = producerShape.GetProperty("properties");
        Assert.Equal("string", producerProperties.GetProperty("CoverageArtifactRetention").GetProperty("type").GetString());
        Assert.False(producerProperties.GetProperty("CoverageArtifactRetention").TryGetProperty("enum", out _));

        var coverageCondition = Assert.Single(producerShape.GetProperty("allOf").EnumerateArray());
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
        Assert.Equal(EvidenceDigest.Sha256("[]"u8), definitions.GetProperty("Plan").GetProperty("properties")
            .GetProperty("DiffDigest").GetProperty("const").GetString());
    }

    [Fact]
    public void Version12SchemaMatchesTheCheckedInOverlayByteForByte()
    {
        var repositoryRoot = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        Assert.True(EvidenceContractSchemaGenerator.IsCurrent(repositoryRoot),
            "Run schema-generate with ForgeTrust.AppSurface.Evidence.Validation to update the checked-in 1.2 schema.");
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
    public async Task SchemaCommandsRegenerateDriftedOutputAndPreserveItWhenTheOverlayIsInvalid()
    {
        using var fixture = TestDirectory.Create();
        var source = GetSchemaMaintenancePaths(PathUtils.FindRepositoryRoot(AppContext.BaseDirectory));
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            (await File.ReadAllTextAsync(source.BaseSchema)).ReplaceLineEndings("\r\n"),
            (await File.ReadAllTextAsync(source.Overlay)).ReplaceLineEndings("\r\n"));
        var expected = await File.ReadAllBytesAsync(source.GeneratedSchema);
        const string drift = "The Evidence Contracts 1.2 schema has drifted. Run schema-generate to update it.";

        Assert.False(File.Exists(paths.GeneratedSchema));
        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify", drift);
        await File.WriteAllTextAsync(paths.GeneratedSchema, "{}\n");

        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify", drift);
        Assert.Equal(0, await RunAsync("schema-generate"));
        var generated = await File.ReadAllBytesAsync(paths.GeneratedSchema);
        Assert.DoesNotContain((byte)'\r', generated);
        Assert.Equal(expected, generated);
        Assert.Equal(0, await RunAsync("schema-verify"));

        await File.WriteAllTextAsync(paths.Overlay, """[{"op":"remove","path":"/missing"}]""");
        Assert.Equal(1, await RunAsync("schema-generate"));
        Assert.Equal(expected, await File.ReadAllBytesAsync(paths.GeneratedSchema));

        Task<int> RunAsync(string operation) => ValidatorProgram.RunAsync(["--operation", operation, "--repository", fixture.Path]);
    }

    [Theory]
    [InlineData("[", "The 1.2 overlay is not valid JSON.")]
    [InlineData("{}", "The 1.2 overlay must be a JSON array.")]
    [InlineData("[null]", "Overlay operation 1: each operation must be a JSON object.")]
    [InlineData("""[{"op":"replace","path":"overlay-content-probe","value":{}}]""", "Overlay operation 1: path must be an absolute JSON Pointer")]
    [InlineData("""[{"op":"replace","path":"/","value":{}}]""", "Overlay operation 1: path must end with a nonempty property name.")]
    [InlineData("""[{"op":"add","path":"/overlay-content-probe~","value":{}}]""", "Overlay operation 1: path contains an invalid JSON Pointer escape.")]
    [InlineData("""[{"op":"add","path":"/title","value":"title"},{"op":"add","path":"/overlay-content-probe~2/child","value":{}}]""", "Overlay operation 2: path contains an invalid JSON Pointer escape.")]
    [InlineData("""[{"op":"add","path":"/overlay-content-probe~2","value":{}}]""", "Overlay operation 1: path contains an invalid JSON Pointer escape.")]
    [InlineData("""[{"op":"replace","path":"/missing/child","value":{}}]""", "Overlay operation 1: path references a missing parent property.")]
    [InlineData("""[{"op":"remove","path":"/$defs/Plan/required/0"}]""", "Overlay operation 1: path must select an object property or append")]
    [InlineData("""[{"op":"add","path":"/$defs/Plan/required/0","value":"RequestedProfileId"}]""", "Overlay operation 1: path must select an object property or append")]
    [InlineData("""[{"path":"/$defs/Plan","value":{}}]""", "Overlay operation 1: op is required.")]
    [InlineData("""[{"op":3,"path":"/$defs/Plan"}]""", "Overlay operation 1: op must be a string.")]
    [InlineData("""[{"op":"overlay-content-probe","path":"/$defs/Plan"}]""", "Overlay operation 1: op must be add, replace, or remove.")]
    [InlineData("""[{"op":"replace","path":"/$defs/Plan"}]""", "Overlay operation 1: value is required")]
    [InlineData("""[{"op":"add","path":"/$defs/Plan","value":{}}]""", "Overlay operation 1: add cannot target an existing property.")]
    [InlineData("""[{"op":"replace","path":"/overlay-content-probe","value":{}}]""", "Overlay operation 1: replace requires an existing target property.")]
    [InlineData("""[{"op":"remove","path":"/$defs/Plan"},{"op":"remove","path":"/overlay-content-probe"}]""", "Overlay operation 2: remove requires an existing target property.")]
    [InlineData("""[{"op":"add","path":"/title","value":"title"},{"op":"remove","path":"/$defs/Plan","\u0070ath":"/overlay-content-probe"}]""", "Overlay operation 2: operation contains duplicate JSON property names.")]
    [InlineData("""[{"op":"add","path":"/example","value":{"overlay-content-probe":1,"overlay-content-probe":2}}]""", "Overlay operation 1: operation contains duplicate JSON property names.")]
    [InlineData("""[{"op":"add","path":"/title","value":"title"},{"op":"add","path":"/overlay-content-probe\uD800","value":true}]""", "Overlay operation 2: operation contains invalid Unicode")]
    [InlineData("""[{"op":"add","path":"/example","value":{"overlay-content-probe\uD800":true}}]""", "Overlay operation 1: operation contains invalid Unicode")]
    [InlineData("""[{"op":"add","path":"/example","value":{"examples":["overlay-content-probe\uDC00"]}}]""", "Overlay operation 1: operation contains invalid Unicode")]
    public async Task InvalidSchemaOverlaysReportTheReasonAndPreserveExistingOutput(string overlay, string expectedDiagnostic)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"$defs":{"Plan":{"required":["ContractVersion"]}}}""", overlay);
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths.GeneratedSchema, expectedDiagnostic);
    }

    [Theory]
    [InlineData("{", "[]", "The 1.1 schema is not valid JSON.")]
    [InlineData("null", "[]", "The 1.1 schema must contain a JSON value.")]
    [InlineData("""{"title":"first","title":"base-content-probe"}""", "[]", "The 1.1 schema contains duplicate JSON property names.")]
    [InlineData("""{"title":"first","title":"base-content-probe"}""", """[{"op":"replace","path":"/title","value":"replacement"}]""", "The 1.1 schema contains duplicate JSON property names.")]
    [InlineData("""{"$defs":{"title":{"test":1,"\u0074est":"base-content-probe"}}}""", "[]", "The 1.1 schema contains duplicate JSON property names.")]
    [InlineData("""{"description":"base-content-probe\uD800"}""", "[]", "The 1.1 schema contains invalid Unicode")]
    public async Task SchemaCommandsReportAnInvalidBaseDocument(string baseSchema, string overlay, string expectedDiagnostic)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, baseSchema, overlay);
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths.GeneratedSchema, expectedDiagnostic);
    }

    [Theory]
    [InlineData(SchemaInput.BaseSchema, false)]
    [InlineData(SchemaInput.Overlay, false)]
    [InlineData(SchemaInput.Overlay, true)]
    public async Task SchemaCommandsIdentifyUnavailableInputs(SchemaInput inputRole, bool isDirectory)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, "{}", "[]");
        var input = inputRole == SchemaInput.Overlay ? paths.Overlay : paths.BaseSchema;
        File.Delete(input);
        if (isDirectory)
        {
            Directory.CreateDirectory(input);
        }

        var fileName = Path.GetFileName(input);
        var expectedDiagnostic = isDirectory
            ? $"Could not read schema input '{fileName}'."
            : $"Required schema input '{fileName}' was not found.";
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths.GeneratedSchema, expectedDiagnostic);
    }

    [Fact]
    public async Task SchemaCommandsReportDirectoryAtGeneratedSchemaPath()
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, "{}", "[]");
        Directory.CreateDirectory(paths.GeneratedSchema);
        var existingFile = TestPathUtils.PathUnder(paths.GeneratedSchema, "existing.txt");
        await File.WriteAllTextAsync(existingFile, "keep existing contents");
        var fileName = Path.GetFileName(paths.GeneratedSchema);

        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify",
            $"Evidence Contracts schema-verify failed. Could not read generated schema '{fileName}'.");
        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-generate",
            $"Evidence Contracts schema-generate failed. Could not write generated schema '{fileName}'.");

        Assert.Equal("keep existing contents", await File.ReadAllTextAsync(existingFile));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(paths.GeneratedSchema)!, "*.tmp"));
    }

    [Fact]
    public async Task SchemaCommandsPreserveExplicitNullValues()
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"properties":{"item":{"const":false,"examples":[]}}}""",
            """
            [{"op":"add","path":"/properties/item/default","value":null},
             {"op":"replace","path":"/properties/item/const","value":null},
             {"op":"add","path":"/properties/item/examples/-","value":null},
             {"op":"add","path":"/title","value":"\uD83D\uDE00"}]
            """);

        Assert.Equal(0, await ValidatorProgram.RunAsync(["--operation", "schema-generate", "--repository", fixture.Path]));
        using var schema = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.GeneratedSchema));
        var item = schema.RootElement.GetProperty("properties").GetProperty("item");
        Assert.Equal(JsonValueKind.Null, item.GetProperty("default").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("const").ValueKind);
        Assert.Equal(JsonValueKind.Null, Assert.Single(item.GetProperty("examples").EnumerateArray()).ValueKind);
        Assert.Equal("\U0001F600", schema.RootElement.GetProperty("title").GetString());
        Assert.Equal(0, await ValidatorProgram.RunAsync(["--operation", "schema-verify", "--repository", fixture.Path]));
    }

    [Fact]
    public async Task SchemaCommandsDecodeEscapedPointerSegmentsOnce()
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, """{"~parent":{"a/b":{}}}""",
            """
            [{"op":"add","path":"/~0parent/a~1b/~01","value":{}},
             {"op":"add","path":"/~0parent/a~1b/~01/~1","value":true}]
            """);

        Assert.Equal(0, await ValidatorProgram.RunAsync(["--operation", "schema-generate", "--repository", fixture.Path]));
        using var schema = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.GeneratedSchema));
        Assert.True(schema.RootElement.GetProperty("~parent").GetProperty("a/b").GetProperty("~1").GetProperty("/").GetBoolean());
        Assert.Equal(0, await ValidatorProgram.RunAsync(["--operation", "schema-verify", "--repository", fixture.Path]));
    }

    [Fact]
    public async Task SchemaGenerateRejectsTheGlobalOutputOption()
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"$defs":{"Plan":{"required":["ContractVersion"]}}}""", "[]");
        var alternateOutput = TestPathUtils.PathUnder(fixture.Path, "alternate-schema.json");

        var result = await ValidatorProgram.RunAsync(
            ["--operation", "schema-generate", "--repository", fixture.Path, "--output", alternateOutput]);

        Assert.Equal(1, result);
        Assert.False(File.Exists(paths.GeneratedSchema));
        Assert.False(File.Exists(alternateOutput));
    }

    private static async Task AssertSchemaCommandsRejectInputAsync(string repository, string generated, string expectedDiagnostic)
    {
        var existingOutput = Encoding.UTF8.GetBytes("existing schema bytes\n");
        await File.WriteAllBytesAsync(generated, existingOutput);

        foreach (var operation in new[] { "schema-generate", "schema-verify" })
        {
            await AssertSchemaCommandFailureAsync(repository, operation, $"Evidence Contracts {operation} failed. {expectedDiagnostic}");
            Assert.Equal(existingOutput, await File.ReadAllBytesAsync(generated));
        }
    }

    private static async Task AssertSchemaCommandFailureAsync(string repository, string operation, string expectedDiagnostic)
    {
        using var standardOutput = new StringWriter();
        using var standardError = new StringWriter();
        var result = await ValidatorProgram.RunAsync(
            ["--operation", operation, "--repository", repository],
            standardOutput: standardOutput, standardError: standardError);

        Assert.Equal(1, result);
        Assert.Empty(standardOutput.ToString());
        Assert.StartsWith(expectedDiagnostic, standardError.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("content-probe", standardError.ToString(), StringComparison.Ordinal);
    }

    private static (string BaseSchema, string Overlay, string GeneratedSchema) CreateSchemaMaintenanceRepository(
        string repositoryRoot, string baseSchema, string overlay)
    {
        var paths = GetSchemaMaintenancePaths(repositoryRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.BaseSchema)!);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.Overlay)!);
        File.WriteAllText(paths.BaseSchema, baseSchema);
        File.WriteAllText(paths.Overlay, overlay);
        return paths;
    }

    private static (string BaseSchema, string Overlay, string GeneratedSchema) GetSchemaMaintenancePaths(string repositoryRoot)
    {
        var contracts = TestPathUtils.PathUnder(repositoryRoot, "Evidence", "ForgeTrust.AppSurface.Evidence.Contracts");
        return (
            TestPathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.1.schema.json"),
            TestPathUtils.PathUnder(contracts, "schema-generation", "evidence-contracts-1.2.overlay.json"),
            TestPathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.2.schema.json"));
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

    private static EvidencePolicy CreatePolicy(EvidenceProfile profile) =>
        new("nightly", "1", profile.Id, [profile], [new EvidencePolicyRule("source", "src/**", profile.Id)]);

    private static EvidenceProducerResult PassingResult() => new("runner", EvidenceProducerOutcome.Passed, ["complete"]);

    public enum SchemaInput
    {
        BaseSchema,
        Overlay,
    }

    private sealed record PlanWrapper(EvidencePlan Plan);
}
