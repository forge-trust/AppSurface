using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidenceScopedCoveragePlannerTests
{
    private const string ProjectPath = "Config/ForgeTrust.AppSurface.Config.Tests/ForgeTrust.AppSurface.Config.Tests.csproj";
    private const string SourcePattern = "Config/ForgeTrust.AppSurface.Config/**";
    private const string Assembly = "ForgeTrust.AppSurface.Config";

    [Fact]
    public void ValidPolicy_ShouldValidateAndPlanTheScopedProducer()
    {
        var policy = CreatePolicy(CreateProducer());

        EvidencePlanner.ValidatePolicy(policy);
        var plan = new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath("Config/ForgeTrust.AppSurface.Config/Feature.cs")]);

        var producer = Assert.Single(plan.Profile.Producers);
        Assert.Equal(ProjectPath, Assert.Single(producer.CoverageScope!.Projects));
        Assert.Equal(Assembly, Assert.Single(producer.CoverageScope.Sources).Assembly);
    }

    [Fact]
    public void PolicyJson_ShouldRoundTripTheDocumentedDeclaration()
    {
        const string json = """
            {
              "id": "config-patch-coverage",
              "kind": "coverage",
              "version": "1.0.0",
              "requiredResources": [],
              "assertionIds": ["appsurface/coverage/patch-scoped@1"],
              "artifactSlots": [
                { "logicalName": "scoped-coverage-receipt", "relativeRoot": "coverage-scope", "mediaType": "application/json", "required": true, "maximumBytes": 262144 }
              ],
              "timeoutSeconds": 900,
              "coverageScope": {
                "projects": ["Config/ForgeTrust.AppSurface.Config.Tests/ForgeTrust.AppSurface.Config.Tests.csproj"],
                "sources": [
                  { "pattern": "Config/ForgeTrust.AppSurface.Config/**", "assembly": "ForgeTrust.AppSurface.Config" }
                ],
                "minPatchLinePercent": 95,
                "minPatchBranchPercent": 85,
                "patchLineMode": "codecov",
                "tolerancePercent": 0.5
              }
            }
            """;

        var producer = EvidenceCanonicalJson.Deserialize<EvidenceProducerDeclaration>(Encoding.UTF8.GetBytes(json));

        EvidencePlanner.ValidatePolicy(CreatePolicy(producer));
        Assert.Equal(95m, producer.CoverageScope!.MinPatchLinePercent);
        Assert.Equal("codecov", producer.CoverageScope.PatchLineMode);
        var canonical = Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(producer));
        Assert.Contains("\"CoverageScope\":{", canonical, StringComparison.Ordinal);
        Assert.Contains("\"Assembly\":\"ForgeTrust.AppSurface.Config\"", canonical, StringComparison.Ordinal);
    }

    // Captured at 1621897d. Pin the old default explicitly to preserve those Debug identities.
    [Theory]
    [InlineData(null, null, "1.0",
        "b14610ab165905b77f9f0aedd5f457c573a25471f5531b47f28d53f149283a22",
        "c82ac9e3a726da4f6b5c0f501175672f168177173d2469d58e1f1fa4aecd7903",
        "7b82fe89d12f2ffb528b6ec665616102ae8ac3e5c4462ccb8d618444373c311b")]
    [InlineData("""{"configuration":"Debug"}""", """{"Configuration":"Debug","Parallelism":1,"TestResults":"None"}""", "1.0",
        "7ffd5252d29e061aa86764b017de56b081d9412b6139d4b2a2029c22e34c6112",
        "e56a9a9deaf6a456aad53646d888653d40e75c3be0a65ed348d8561eab7e8faf",
        "bb64de47ba4c482d2cb64c95c314e18f0da727238e1ed362be855f2974e1b39d")]
    [InlineData("""{"configuration":"Release","testResults":"Junit","parallelism":32}""", """{"Configuration":"Release","Parallelism":32,"TestResults":"Junit"}""", "1.0",
        "aaae51699e557b5db90d685e475c2b21b1d6002b3d187a49c9a027ac8dfd2082",
        "f93cc789a036c4c217412e3b9c999a147f44ebceb8d7514170c54724dc22005b",
        "bb8a369981a9a77f1455ab9413451f59562e842be7cd177dd116df9515a790e1")]
    [InlineData("""{"configuration":"Debug","cooperativeChildLifetime":true}""", """{"Configuration":"Debug","CooperativeChildLifetime":true,"Parallelism":1,"TestResults":"None"}""", "1.1",
        "ff9f49b0a92d9d3bdad01ba44d860eac48511471c71feff9dee812c4ad0a78aa",
        "f4d377a009e1dbd687fcb2986b36e279bdad4f4b88638f6be1cc0a99c0a828f8",
        "edbb041d0a40d5210d103cbea009cfa083adff58dead020b77aa356dd11d0b2d")]
    public void ScalarExecution_PreservesCanonicalBytesAndIdentity(string? input, string? canonical, string version,
        string policyDigest, string planDigest, string declarationKey)
    {
        var execution = input is null ? null : EvidenceCanonicalJson.Deserialize<EvidenceCoverageExecutionOptions>(Encoding.UTF8.GetBytes(input));
        var producer = CreateProducer() with { CoverageExecution = execution };
        var plan = new EvidencePlanner().Resolve(CreatePolicy(producer), [new NormalizedDiffPath("Config/ForgeTrust.AppSurface.Config/Feature.cs")]);

        Assert.Equal(canonical, execution is null ? null : Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(execution)));
        Assert.Equal(version, plan.ContractVersion);
        Assert.Equal(policyDigest, plan.PolicyDigest);
        Assert.Equal(planDigest, plan.PlanDigest);
        Assert.Equal(declarationKey, EvidenceProducerIdentityBuilder.CanonicalDeclarationHash(producer));
    }

    [Fact]
    public void EmptyExecution_ResolvesToExplicitReleaseForPolicyAndPlanIdentity()
    {
        var defaults = EvidenceCanonicalJson.Deserialize<EvidenceCoverageExecutionOptions>("{}"u8);
        Assert.Equal(new EvidenceCoverageExecutionOptions(Configuration: "Release"), defaults);

        var implicitPlan = Plan(defaults);
        var releasePlan = Plan(new(Configuration: "Release"));
        var debugPlan = Plan(new(Configuration: "Debug"));
        Assert.Equal(releasePlan.PolicyDigest, implicitPlan.PolicyDigest);
        Assert.Equal(releasePlan.PlanDigest, implicitPlan.PlanDigest);
        Assert.NotEqual(debugPlan.PlanDigest, implicitPlan.PlanDigest);

        static EvidencePlan Plan(EvidenceCoverageExecutionOptions execution) =>
            new EvidencePlanner().Resolve(CreatePolicy(CreateProducer() with { CoverageExecution = execution }),
                [new NormalizedDiffPath("Config/ForgeTrust.AppSurface.Config/Feature.cs")]);
    }

    [Fact]
    public void StructuredExecution_RoundTripsWithBothSerializers()
    {
        var options = EvidenceCanonicalJson.Deserialize<EvidenceCoverageExecutionOptions>("""
            {"extension":{"items":[1]},"parallelism":{"exclusiveTestProjects":["tests/S/S.csproj"],"limit":2},
             "testResults":"Junit","cooperativeChildLifetime":true}
            """u8);

        Assert.Equal("Release", options.Configuration);
        Assert.Equal(2, options.Parallelism);
        Assert.Equal(["tests/S/S.csproj"], options.ExclusiveTestProjects);
        Assert.Equal(EvidenceCoverageTestResultFormat.Junit, options.TestResults);
        Assert.True(options.CooperativeChildLifetime);
        var canonical = EvidenceCanonicalJson.Serialize(options);
        Assert.Equal("""
            {"Configuration":"Release","CooperativeChildLifetime":true,"Parallelism":{"ExclusiveTestProjects":["tests/S/S.csproj"],"Limit":2},"TestResults":"Junit"}
            """, Encoding.UTF8.GetString(canonical));
        Assert.Equal(canonical, EvidenceCanonicalJson.Serialize(EvidenceCanonicalJson.Deserialize<EvidenceCoverageExecutionOptions>(canonical)));

        var serializer = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.Serialize(options, serializer);
        Assert.Equal("""
            {"configuration":"Release","testResults":1,"parallelism":{"limit":2,"exclusiveTestProjects":["tests/S/S.csproj"]},"cooperativeChildLifetime":true}
            """, json);
        Assert.Equal(canonical, EvidenceCanonicalJson.Serialize(JsonSerializer.Deserialize<EvidenceCoverageExecutionOptions>(json, serializer)!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Execution_RoundTripsSnakeCaseSettings(bool structured)
    {
        var serializer = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var execution = new EvidenceCoverageExecutionOptions("Release", EvidenceCoverageTestResultFormat.Junit, 2)
        {
            CooperativeChildLifetime = true,
            ExclusiveTestProjects = structured ? ["tests/S/S.csproj"] : null,
        };

        var json = JsonSerializer.Serialize(execution, serializer);
        Assert.Contains("\"test_results\":1", json, StringComparison.Ordinal);
        Assert.Contains("\"cooperative_child_lifetime\":true", json, StringComparison.Ordinal);
        Assert.Contains(structured ? "\"exclusive_test_projects\":" : "\"parallelism\":2", json, StringComparison.Ordinal);
        var restored = JsonSerializer.Deserialize<EvidenceCoverageExecutionOptions>(json, serializer);
        Assert.Equal(EvidenceCanonicalJson.Serialize(execution), EvidenceCanonicalJson.Serialize(restored!));
    }

    [Theory]
    [InlineData("""{"test_results":1,"TEST_RESULTS":0}""")]
    [InlineData("""{"TestResults":1,"test_results":0}""")]
    [InlineData("""{"exclusive_test_projects":["tests/S/S.csproj"]}""")]
    [InlineData("""{"parallelism":{"limit":2,"exclusive_test_projects":[],"EXCLUSIVE_TEST_PROJECTS":[]}}""")]
    [InlineData("""{"parallelism":{"limit":2,"exclusive_test_projects":[],"ExclusiveTestProjects":[]}}""")]
    [InlineData("""{"parallelism":{"limit":2,"exclusive_test_projects":[],"extra":true}}""")]
    public void Execution_RejectsAmbiguousOrInvalidSnakeCaseMembers(string json)
    {
        var serializer = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EvidenceCoverageExecutionOptions>(json, serializer));
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""{"configuration":null}""")]
    [InlineData("""{"configuration":42}""")]
    [InlineData("""{"testResults":1}""")]
    [InlineData("""{"testResults":"unknown"}""")]
    [InlineData("""{"cooperativeChildLifetime":null}""")]
    [InlineData("""{"parallelism":null}""")]
    [InlineData("""{"parallelism":"2"}""")]
    [InlineData("""{"parallelism":1.5}""")]
    [InlineData("""{"parallelism":1,"Parallelism":2}""")]
    [InlineData("""{"parallelism":2,"exclusiveTestProjects":[]}""")]
    [InlineData("""{"parallelism":{}}""")]
    [InlineData("""{"parallelism":{"limit":2}}""")]
    [InlineData("""{"parallelism":{"exclusiveTestProjects":[]}}""")]
    [InlineData("""{"parallelism":{"limit":2,"exclusiveTestProjects":null}}""")]
    [InlineData("""{"parallelism":{"limit":2,"exclusiveTestProjects":[null]}}""")]
    [InlineData("""{"parallelism":{"limit":2,"exclusiveTestProjects":[42]}}""")]
    [InlineData("""{"parallelism":{"limit":2,"exclusiveTestProjects":"file"}}""")]
    [InlineData("""{"parallelism":{"limit":"2","exclusiveTestProjects":[]}}""")]
    [InlineData("""{"parallelism":{"limit":null,"exclusiveTestProjects":[]}}""")]
    [InlineData("""{"parallelism":{"limit":1.5,"exclusiveTestProjects":[]}}""")]
    [InlineData("""{"parallelism":{"limit":2,"Limit":3,"exclusiveTestProjects":[]}}""")]
    [InlineData("""{"parallelism":{"limit":2,"exclusiveTestProjects":[],"unexpected":true}}""")]
    public void MalformedExecution_RejectsInvalidShapes(string json) =>
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidenceCoverageExecutionOptions>(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("""{"parallelism":1,"Parallelism":2}""")]
    [InlineData("""{"parallelism":{"limit":2,"Limit":1,"exclusiveTestProjects":[]}}""")]
    [InlineData("""{"parallelism":{"limit":2,"exclusiveTestProjects":[],"ExclusiveTestProjects":[]}}""")]
    public void DirectSerializer_AlsoRejectsAmbiguousSchedules(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EvidenceCoverageExecutionOptions>(json));

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    public void StructuredExecution_AcceptsExactScopeAtBounds(int count)
    {
        var paths = Enumerable.Range(0, count).Select(i => $"tests/P{i}/P{i}.csproj").ToArray();
        var producer = CreateProducer() with
        {
            CoverageScope = CreateScope() with { Projects = paths },
            CoverageExecution = new(Parallelism: count) { ExclusiveTestProjects = paths },
        };

        var policy = CreatePolicy(producer);
        EvidencePlanner.ValidatePolicy(policy);
        var roundTrip = EvidenceCanonicalJson.Deserialize<EvidencePolicy>(EvidenceCanonicalJson.Serialize(policy));
        EvidencePlanner.ValidatePolicy(roundTrip);
        var failure = Assert.Throws<EvidencePlanningException>(() => new EvidencePlanner().ResolveProfile(roundTrip, "config-scoped"));
        Assert.Equal("ASEVD163", failure.Code);
    }

    public static TheoryData<string[]> InvalidExclusiveProjects => new()
    {
        Array.Empty<string>(),
        Enumerable.Range(0, 33).Select(i => $"tests/P{i}/P{i}.csproj").ToArray(),
        new[] { ProjectPath, ProjectPath },
        new[] { ProjectPath, ProjectPath.ToUpperInvariant() },
        new[] { ProjectPath.ToUpperInvariant() },
        new[] { "./" + ProjectPath },
        new[] { "../" + ProjectPath },
        new[] { "/" + ProjectPath },
        new[] { Path.GetFileName(ProjectPath) },
        new[] { "other/Other.csproj" },
    };

    [Theory]
    [MemberData(nameof(InvalidExclusiveProjects))]
    public void InvalidExclusiveSubset_RejectsTypedAndSerializedPolicies(string[] exclusive)
    {
        var producer = CreateProducer() with
        {
            CoverageScope = CreateScope() with { Projects = [ProjectPath, "tests/Other/Other.csproj"] },
            CoverageExecution = new() { ExclusiveTestProjects = exclusive },
        };

        AssertCode(producer, "ASEVD168", producer.Id);
        var read = EvidenceCanonicalJson.Deserialize<EvidenceProducerDeclaration>(EvidenceCanonicalJson.Serialize(producer));
        AssertCode(read, "ASEVD168", "coverageScope.projects");
    }

    [Fact]
    public void StructuredExecution_RejectsWrongKindMissingScopeAndInvalidTypedPaths()
    {
        var producer = CreateProducer() with { CoverageExecution = new() { ExclusiveTestProjects = [ProjectPath] } };

        AssertCode(producer with { Kind = "custom" }, "ASEVD168", producer.Id);
        AssertCode(producer with { Kind = "custom", CoverageScope = null }, "ASEVD168", "integer");
        AssertCode(producer with { CoverageScope = null }, "ASEVD168", "coverageScope");
        AssertCode(producer with { CoverageScope = CreateScope() with { Projects = [] } }, "ASEVD153", "coverageScope.projects");
        AssertCode(producer with { CoverageExecution = new() { ExclusiveTestProjects = [null!] } }, "ASEVD168", "coverageScope.projects");
        foreach (var limit in new[] { 0, 33 })
        {
            AssertCode(producer with { CoverageExecution = producer.CoverageExecution with { Parallelism = limit } }, "ASEVD130", "parallelism");
        }
    }

    [Fact]
    public void StructuredExecution_ChecksUnselectedProfilesForBothSelectionModes()
    {
        var producer = CreateProducer() with { CoverageExecution = new(Parallelism: 2) { ExclusiveTestProjects = ["tests/Wrong.csproj"] } };
        var policy = CreatePolicy(producer);
        var docs = new EvidenceProfile("docs", EvidenceProfileScope.Targeted, [], [], []);
        policy = policy with { Profiles = [.. policy.Profiles, docs], Rules = [new EvidencePolicyRule("docs-only", "docs/**", docs.Id)] };

        var planner = new EvidencePlanner();
        var pathError = Assert.Throws<EvidencePlanningException>(() => planner.Resolve(policy, [new NormalizedDiffPath("docs/guide.md")]));
        var namedError = Assert.Throws<EvidencePlanningException>(() => planner.ResolveProfile(policy, docs.Id));
        Assert.Equal("ASEVD168", pathError.Code);
        Assert.Equal("ASEVD168", namedError.Code);
    }

    [Fact]
    public void AbsentScopeBlock_ShouldKeepExistingCanonicalDeclarationBytes()
    {
        var declaration = new EvidenceProducerDeclaration("coverage", "coverage", "1", [], ["coverage/a@1"], [], 60,
            new EvidenceCoverageGateRequirements(90, 80));
        var shapeBeforeScopeBlock = new
        {
            declaration.Id,
            declaration.Kind,
            declaration.Version,
            declaration.RequiredResources,
            declaration.AssertionIds,
            declaration.ArtifactSlots,
            declaration.TimeoutSeconds,
            declaration.CoverageGate,
            declaration.CoverageArtifactRetention,
        };

        Assert.Equal(EvidenceCanonicalJson.Serialize(shapeBeforeScopeBlock), EvidenceCanonicalJson.Serialize(declaration));
        Assert.Equal(EvidenceDigest.CanonicalSha256(shapeBeforeScopeBlock), EvidenceDigest.CanonicalSha256(declaration));
    }

    [Fact]
    public void ScopeChange_ShouldChangeThePolicyDigest()
    {
        var original = CreatePolicy(CreateProducer());
        var changed = CreatePolicy(CreateProducer() with
        {
            CoverageScope = CreateScope() with { Sources = [new EvidenceCoverageScopeSource(SourcePattern, "Other.Assembly")] },
        });

        Assert.NotEqual(EvidenceDigest.CanonicalSha256(original), EvidenceDigest.CanonicalSha256(changed));
    }

    [Fact]
    public void ScopeOnAnotherKind_ShouldFailWithAsevd150() =>
        AssertCode(CreateProducer() with { Kind = "custom" }, "ASEVD150", "only kind 'coverage' may");

    [Fact]
    public void ScopedAssertionWithoutAScope_ShouldFailWithAsevd157() =>
        AssertCode(CreateProducer() with { CoverageScope = null }, "ASEVD157", "without a coverageScope block");

    [Fact]
    public void ScopedAssertionOnAnotherKind_ShouldFailWithAsevd157() =>
        AssertCode(
            new EvidenceProducerDeclaration("custom", "custom", "1", [], [EvidenceScopedCoverageContract.AssertionId], [], 60),
            "ASEVD157",
            "remove the scoped assertion id");

    [Theory]
    [InlineData("has space")]
    [InlineData("..")]
    [InlineData("a/b")]
    public void UnsafeId_ShouldFailWithAsevd151(string id) =>
        AssertCode(CreateProducer() with { Id = id }, "ASEVD151", "one safe path segment");

    [Fact]
    public void ScopeWithACoverageGate_ShouldFailWithAsevd152() =>
        AssertCode(CreateProducer() with { CoverageGate = new EvidenceCoverageGateRequirements(90, 80) }, "ASEVD152", "both coverageScope and coverageGate");

    public static TheoryData<string[]?> InvalidProjects => new()
    {
        null,
        Array.Empty<string>(),
        Enumerable.Range(0, EvidenceScopedCoverageContract.MaximumProjects + 1).Select(static index => $"tests/P{index}/P{index}.csproj").ToArray(),
        new[] { "tests/A/A.dll" },
        new[] { "../A/A.csproj" },
        new[] { "/abs/A.csproj" },
        new[] { "tests\\A\\A.csproj" },
        new[] { "A.Tests.csproj" },
        new[] { ProjectPath, ProjectPath.ToUpperInvariant() },
        new[] { (string)null! },
        new[] { new string('a', EvidenceScopedCoverageContract.MaximumPathLength) + ".csproj" },
    };

    [Theory]
    [MemberData(nameof(InvalidProjects))]
    public void InvalidProjects_ShouldFailWithAsevd153(string[]? projects) =>
        AssertCode(CreateProducer() with { CoverageScope = CreateScope() with { Projects = projects! } }, "ASEVD153", "coverageScope.projects");

    public static TheoryData<EvidenceCoverageScopeSource[]?> InvalidSources => new()
    {
        null,
        Array.Empty<EvidenceCoverageScopeSource>(),
        Enumerable.Range(0, EvidenceScopedCoverageContract.MaximumSources + 1).Select(static index => new EvidenceCoverageScopeSource($"src/S{index}/**", "A")).ToArray(),
        new[] { (EvidenceCoverageScopeSource)null! },
        new[] { new EvidenceCoverageScopeSource(null!, Assembly) },
        new[] { new EvidenceCoverageScopeSource("src/a?.cs", Assembly) },
        new[] { new EvidenceCoverageScopeSource("src/**x/a.cs", Assembly) },
        new[] { new EvidenceCoverageScopeSource("src/" + new string('a', EvidenceScopedCoverageContract.MaximumPathLength), Assembly) },
        new[] { new EvidenceCoverageScopeSource(SourcePattern, "") },
        new[] { new EvidenceCoverageScopeSource(SourcePattern, null!) },
        new[] { new EvidenceCoverageScopeSource(SourcePattern, "Bad Name") },
        new[] { new EvidenceCoverageScopeSource(SourcePattern, new string('a', EvidenceScopedCoverageContract.MaximumAssemblyNameLength + 1)) },
        new[] { new EvidenceCoverageScopeSource(SourcePattern, Assembly), new EvidenceCoverageScopeSource(SourcePattern, Assembly) },
    };

    [Theory]
    [MemberData(nameof(InvalidSources))]
    public void InvalidSources_ShouldFailWithAsevd154(EvidenceCoverageScopeSource[]? sources) =>
        AssertCode(CreateProducer() with { CoverageScope = CreateScope() with { Sources = sources! } }, "ASEVD154", "coverageScope.sources");

    public static TheoryData<EvidenceCoverageScope> InvalidThresholds => new()
    {
        CreateScope() with { MinPatchLinePercent = null, MinPatchBranchPercent = null },
        CreateScope() with { MinPatchLinePercent = 101 },
        CreateScope() with { MinPatchLinePercent = -1 },
        CreateScope() with { MinPatchBranchPercent = 100.5m },
        CreateScope() with { TolerancePercent = -0.1m },
        CreateScope() with { PatchLineMode = "lines" },
    };

    [Theory]
    [MemberData(nameof(InvalidThresholds))]
    public void InvalidThresholds_ShouldFailWithAsevd155(EvidenceCoverageScope scope) =>
        AssertCode(CreateProducer() with { CoverageScope = scope }, "ASEVD155", "invalid coverageScope thresholds");

    [Fact]
    public void BranchThresholdOnlyAndUppercaseMode_ShouldValidate() =>
        EvidencePlanner.ValidatePolicy(CreatePolicy(CreateProducer() with
        {
            CoverageScope = CreateScope() with { MinPatchLinePercent = null, PatchLineMode = "CODECOV" },
        }));

    [Theory]
    [InlineData("")]
    [InlineData("coverage/repository@1")]
    [InlineData(EvidenceScopedCoverageContract.AssertionId + "|coverage/repository@1")]
    public void WrongAssertionIds_ShouldFailWithAsevd156(string assertionIds) =>
        AssertCode(
            CreateProducer() with { AssertionIds = assertionIds.Split('|', StringSplitOptions.RemoveEmptyEntries) },
            "ASEVD156",
            "never closes a repository-wide coverage assertion");

    public static TheoryData<EvidenceArtifactSlot[]> InvalidSlots => new()
    {
        Array.Empty<EvidenceArtifactSlot>(),
        new[] { Slot(262144), Slot(262144) with { LogicalName = "extra" } },
        new[] { Slot(262144) with { LogicalName = "receipt" } },
        new[] { Slot(262144) with { MediaType = "text/plain" } },
        new[] { Slot(262144) with { RelativeRoot = "coverage" } },
        new[] { Slot(262144) with { Required = false } },
        new[] { Slot(262144) with { MaximumFiles = 1 } },
    };

    [Theory]
    [MemberData(nameof(InvalidSlots))]
    public void InvalidReceiptSlot_ShouldFailWithAsevd158(EvidenceArtifactSlot[] slots) =>
        AssertCode(CreateProducer() with { ArtifactSlots = slots }, "ASEVD158", "\"maximumBytes\": 262144");

    [Fact]
    public void ReceiptSlotBelowTheDerivedMinimum_ShouldFailWithAsevd159()
    {
        var minimum = EvidenceScopedCoverageContract.GetMinimumReceiptBytes(CreateScope());

        AssertCode(CreateProducer() with { ArtifactSlots = [Slot(minimum - 1)] }, "ASEVD159", $"at least {minimum}");
        EvidencePlanner.ValidatePolicy(CreatePolicy(CreateProducer() with { ArtifactSlots = [Slot(minimum)] }));
    }

    [Fact]
    public void ReleaseProfile_ShouldFailWithAsevd160()
    {
        var producer = CreateProducer();
        var policy = CreatePolicy(producer) with
        {
            Profiles = [CreatePolicy(producer).Profiles[0] with { Scope = EvidenceProfileScope.Release }],
        };

        var exception = Assert.Throws<EvidencePlanningException>(() => EvidencePlanner.ValidatePolicy(policy));

        Assert.Equal("ASEVD160", exception.Code);
        Assert.Contains("only in a Targeted profile", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/A/**", "src/A/Feature.cs")]
    [InlineData("src/*/**", "src/B/**")]
    [InlineData("src/A", "src/A/**")]
    [InlineData("src/A/**", "src/A")]
    [InlineData("src/A/Feature.cs", "src/A/Feature.cs/**/**")]
    [InlineData("**/*.cs", "src/B/**")]
    public void OverlappingSourcesWithDifferentAssemblies_ShouldFailWithAsevd161(string left, string right) =>
        AssertCode(
            CreateProducer() with
            {
                CoverageScope = CreateScope() with
                {
                    Sources = [new EvidenceCoverageScopeSource(left, "Alpha"), new EvidenceCoverageScopeSource(right, "Beta")],
                },
            },
            "ASEVD161",
            "can match the same path with different assemblies");

    [Theory]
    [InlineData("src/A/**", "src/B/**")]
    [InlineData("src/A/Feature.cs", "src/A/Other.cs")]
    [InlineData("src/A", "src/A/Feature.cs")]
    [InlineData("src/A/x/**", "src/A/y/*.cs")]
    public void DisjointSourcesWithDifferentAssemblies_ShouldValidate(string left, string right) =>
        EvidencePlanner.ValidatePolicy(CreatePolicy(CreateProducer() with
        {
            CoverageScope = CreateScope() with
            {
                Sources = [new EvidenceCoverageScopeSource(left, "Alpha"), new EvidenceCoverageScopeSource(right, "Beta")],
            },
        }));

    [Fact]
    public void OverlappingSourcesWithTheSameAssembly_ShouldValidate() =>
        EvidencePlanner.ValidatePolicy(CreatePolicy(CreateProducer() with
        {
            CoverageScope = CreateScope() with
            {
                Sources = [new EvidenceCoverageScopeSource("src/A/**", "Alpha"), new EvidenceCoverageScopeSource("src/A/*.cs", "Alpha")],
            },
        }));

    [Fact]
    public void ObligationForARepositoryWideAssertion_ShouldFailWithAsevd115()
    {
        var producer = CreateProducer();
        var policy = CreatePolicy(producer);
        policy = policy with
        {
            Profiles =
            [
                policy.Profiles[0] with
                {
                    Obligations = [new EvidenceObligation("coverage", "code", "Repository coverage.", [producer.Id], "appsurface/coverage/solution-complete@1")],
                },
            ],
        };

        var exception = Assert.Throws<EvidencePlanningException>(() => EvidencePlanner.ValidatePolicy(policy));

        Assert.Equal("ASEVD115", exception.Code);
    }

    [Fact]
    public void MinimumReceiptBytes_ShouldGrowWithDeclaredPathsAndRejectNull()
    {
        var small = EvidenceScopedCoverageContract.GetMinimumReceiptBytes(CreateScope());
        var larger = EvidenceScopedCoverageContract.GetMinimumReceiptBytes(CreateScope() with { Projects = [ProjectPath, "tests/Other/Other.csproj"] });
        var nullLists = EvidenceScopedCoverageContract.GetMinimumReceiptBytes(new EvidenceCoverageScope(null!, [null!, new EvidenceCoverageScopeSource(null!, null!)]));

        Assert.True(larger > small);
        Assert.True(small <= 262144, "The documented example slot must hold a one-project, one-source receipt.");
        Assert.Equal(8192 + (EvidenceScopedCoverageContract.MaximumUnknownFiles * ((6L * EvidenceScopedCoverageContract.MaximumReceiptPathLength) + 64)) + 256, nullLists);
        Assert.Throws<ArgumentNullException>(() => EvidenceScopedCoverageContract.GetMinimumReceiptBytes(null!));
    }

    internal static EvidenceCoverageScope CreateScope() =>
        new([ProjectPath], [new EvidenceCoverageScopeSource(SourcePattern, Assembly)], 95, 85, "codecov", 0.5m);

    internal static EvidenceArtifactSlot Slot(long maximumBytes) =>
        new(EvidenceScopedCoverageContract.ReceiptSlotLogicalName, EvidenceScopedCoverageContract.ReceiptRelativeRoot, EvidenceScopedCoverageContract.ReceiptMediaType, true, maximumBytes);

    internal static EvidenceProducerDeclaration CreateProducer() =>
        new("config-patch-coverage", "coverage", "1.0.0", [], [EvidenceScopedCoverageContract.AssertionId], [Slot(262144)], 900)
        {
            CoverageScope = CreateScope(),
        };

    internal static EvidencePolicy CreatePolicy(EvidenceProducerDeclaration producer) => new(
        "sample",
        "1",
        "config-scoped",
        [
            new EvidenceProfile(
                "config-scoped",
                EvidenceProfileScope.Targeted,
                [],
                [producer],
                [new EvidenceObligation("config-patch", "code", "Changed Config lines are covered by Config tests.", [producer.Id], EvidenceScopedCoverageContract.AssertionId)]),
        ],
        []);

    private static void AssertCode(EvidenceProducerDeclaration producer, string code, string messageOrActionFragment)
    {
        var exception = Assert.Throws<EvidencePlanningException>(() => EvidencePlanner.ValidatePolicy(CreatePolicy(producer)));

        Assert.Equal(code, exception.Code);
        Assert.Contains(messageOrActionFragment, exception.Message + " " + exception.Fix, StringComparison.Ordinal);
    }
}
