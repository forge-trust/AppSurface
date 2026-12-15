using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>
/// Covers test group selection in a <c>test</c> producer: the policy shape, the planner rules, the contract
/// version and the receipt size floor.
/// </summary>
public sealed class EvidenceTestGroupTests
{
    private const string ProjectPath = "tests/Tooling.Tests/Tooling.Tests.csproj";
    private const string Group = "lifecycle-cli";

    [Fact]
    public void PolicyJson_ShouldReadAGroupFromTheFilterObjectAndRoundTrip()
    {
        const string json = """
            { "path": "tests/Tooling.Tests/Tooling.Tests.csproj", "filter": { "group": "lifecycle-cli" }, "minimumTests": 10 }
            """;

        var project = EvidenceCanonicalJson.Deserialize<EvidenceTestProject>(Encoding.UTF8.GetBytes(json));

        Assert.Equal(ProjectPath, project.Path);
        Assert.Equal(Group, project.Group);
        Assert.Null(project.Filter);
        Assert.Equal(10, project.MinimumTests);
        var canonical = EvidenceCanonicalJson.Serialize(project);
        Assert.Equal(
            """{"Filter":{"Group":"lifecycle-cli"},"MinimumTests":10,"Path":"tests/Tooling.Tests/Tooling.Tests.csproj"}""",
            Encoding.UTF8.GetString(canonical));
        Assert.Equal(project, EvidenceCanonicalJson.Deserialize<EvidenceTestProject>(canonical));
    }

    [Fact]
    public void PolicyJson_ShouldIgnoreCaseAndUnknownEntryPropertiesAndAcceptNulls()
    {
        const string json = """
            { "FUTURE": { "nested": [1, 2] }, "PATH": "tests/Tooling.Tests/Tooling.Tests.csproj", "FILTER": { "GROUP": "lifecycle-cli" }, "minimumtests": null }
            """;

        var project = EvidenceCanonicalJson.Deserialize<EvidenceTestProject>(Encoding.UTF8.GetBytes(json));
        var withoutSelection = EvidenceCanonicalJson.Deserialize<EvidenceTestProject>(
            """{ "path": "tests/Tooling.Tests/Tooling.Tests.csproj", "filter": null }"""u8);

        Assert.Equal(new EvidenceTestProject(ProjectPath) { Group = Group }, project);
        Assert.Equal(new EvidenceTestProject(ProjectPath), withoutSelection);
    }

    [Theory]
    [InlineData("""{ "path": "a.csproj", "filter": {} }""")]
    [InlineData("""{ "path": "a.csproj", "filter": { "group": "a", "future": "b" } }""")]
    [InlineData("""{ "path": "a.csproj", "filter": { "future": "b" } }""")]
    [InlineData("""{ "path": "a.csproj", "filter": { "group": 1 } }""")]
    [InlineData("""{ "path": "a.csproj", "filter": { "group": null } }""")]
    [InlineData("""{ "path": "a.csproj", "filter": { "group": { "id": "a" } } }""")]
    [InlineData("""{ "path": "a.csproj", "filter": 1 }""")]
    [InlineData("""{ "path": "a.csproj", "filter": ["Name=A"] }""")]
    [InlineData("""{ "path": "a.csproj", "minimumTests": "1" }""")]
    [InlineData("""{ "path": "a.csproj", "minimumTests": 1.5 }""")]
    [InlineData("""{ "path": 1 }""")]
    [InlineData("""{ "path": null }""")]
    [InlineData("""{ "filter": "Name=A" }""")]
    [InlineData("""{}""")]
    [InlineData("\"a.csproj\"")]
    [InlineData("""["a.csproj"]""")]
    public void PolicyJson_ShouldRejectAnUnsupportedProjectEntry(string json) =>
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidenceTestProject>(Encoding.UTF8.GetBytes(json)));

    /// <summary>
    /// Regression guard for the reason the group is written inside <c>Filter</c>: a reader that expects a string
    /// there must fail, as the released reader does, instead of running the project unfiltered.
    /// </summary>
    [Fact]
    public void GroupEntry_ShouldNotLoadInAReaderThatExpectsAFilterString()
    {
        var canonical = EvidenceCanonicalJson.Serialize(new EvidenceTestProject(ProjectPath) { Group = Group });

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ReleasedTestProject>(canonical));
    }

    [Fact]
    public void EntryWithoutAGroup_ShouldKeepItsEarlierCanonicalBytes()
    {
        var full = new EvidenceTestProject(ProjectPath) { Filter = "Name=A", MinimumTests = 2 };

        Assert.Equal(
            EvidenceCanonicalJson.Serialize(new { full.Path, full.Filter, full.MinimumTests }),
            EvidenceCanonicalJson.Serialize(full));
        Assert.Equal(
            EvidenceCanonicalJson.Serialize(new { Path = ProjectPath }),
            EvidenceCanonicalJson.Serialize(new EvidenceTestProject(ProjectPath)));
    }

    [Fact]
    public void FilterBesideGroup_ShouldBeRejectedAndNeverSerializeToAReadableEntry()
    {
        var both = new EvidenceTestProject(ProjectPath) { Filter = "Name=A", Group = Group };

        AssertCode(CreateProducer(both), "ASEVD166", "both a filter and group 'lifecycle-cli'");
        var canonical = EvidenceCanonicalJson.Serialize(both);
        Assert.Contains("\"Filter\":{\"Expression\":\"Name=A\",\"Group\":\"lifecycle-cli\"}", Encoding.UTF8.GetString(canonical), StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidenceTestProject>(canonical));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a b")]
    [InlineData("a=b")]
    [InlineData("a|b")]
    [InlineData("a&b")]
    [InlineData("(a)")]
    [InlineData("a!")]
    [InlineData("a~b")]
    [InlineData("a\\b")]
    [InlineData("a\nb")]
    [InlineData("é")]
    public void InvalidGroup_ShouldBeRejected(string group)
    {
        Assert.False(EvidenceTestProducerContract.IsValidGroup(group));
        Assert.Throws<ArgumentException>(() => EvidenceTestProducerContract.GetGroupFilter(group));
        AssertCode(CreateProducer(new EvidenceTestProject(ProjectPath) { Group = group }), "ASEVD167", "group");
    }

    [Fact]
    public void GroupLengthBoundaryAndCharacters_ShouldBeEnforced()
    {
        EvidencePlanner.ValidatePolicy(CreatePolicy(CreateProducer(new EvidenceTestProject(ProjectPath) { Group = new string('a', 64) })));
        EvidencePlanner.ValidatePolicy(CreatePolicy(CreateProducer(new EvidenceTestProject(ProjectPath) { Group = "A.b_c-1" })));
        AssertCode(CreateProducer(new EvidenceTestProject(ProjectPath) { Group = new string('a', 65) }), "ASEVD167", "65 characters");
        Assert.False(EvidenceTestProducerContract.IsValidGroup(null));
    }

    [Fact]
    public void GroupFilter_ShouldBeTheTestGroupTraitFilter()
    {
        Assert.Equal("TestGroup", EvidenceTestProducerContract.GroupTraitName);
        Assert.Equal("TestGroup=lifecycle-cli", EvidenceTestProducerContract.GetGroupFilter(Group));
        Assert.Equal("TestGroup=lifecycle-cli", EvidenceTestProducerContract.GetEffectiveFilter(new EvidenceTestProject(ProjectPath) { Group = Group }));
        Assert.Equal("Name=A", EvidenceTestProducerContract.GetEffectiveFilter(new EvidenceTestProject(ProjectPath) { Filter = "Name=A" }));
        Assert.Null(EvidenceTestProducerContract.GetEffectiveFilter(new EvidenceTestProject(ProjectPath)));
        Assert.Throws<ArgumentNullException>(() => EvidenceTestProducerContract.GetEffectiveFilter(null!));
        Assert.Throws<ArgumentException>(() => EvidenceTestProducerContract.GetEffectiveFilter(new EvidenceTestProject(ProjectPath) { Group = "a b" }));
    }

    [Fact]
    public void SameGroupInSeveralProjects_ShouldBeAccepted() =>
        EvidencePlanner.ValidatePolicy(CreatePolicy(CreateProducer(
            new EvidenceTestProject(ProjectPath) { Group = Group },
            new EvidenceTestProject("tests/Other.Tests/Other.Tests.csproj") { Group = Group, MinimumTests = 3 },
            new EvidenceTestProject("tests/Third.Tests/Third.Tests.csproj") { Filter = "Name=A" })));

    [Fact]
    public void GroupIdAndTheEquivalentFilter_ShouldEachGiveADifferentPlan()
    {
        var plans = new[]
        {
            Resolve(CreateProducer(new EvidenceTestProject(ProjectPath))),
            Resolve(CreateProducer(new EvidenceTestProject(ProjectPath) { Group = "a" })),
            Resolve(CreateProducer(new EvidenceTestProject(ProjectPath) { Group = "b" })),
            Resolve(CreateProducer(new EvidenceTestProject(ProjectPath) { Filter = "TestGroup=a" })),
        };

        Assert.Equal(4, plans.Select(static plan => plan.PlanDigest).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(4, plans.Select(static plan => plan.PolicyDigest).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void ChangedPathPlan_ShouldUseContractOnePointTwoOnlyWhenThePolicySelectsAGroup()
    {
        var withoutGroup = Resolve(CreateProducer());
        var withGroup = Resolve(CreateProducer(new EvidenceTestProject(ProjectPath) { Group = Group }));

        Assert.Equal("1.0", withoutGroup.ContractVersion);
        Assert.Equal("1.2", withGroup.ContractVersion);
        Assert.Null(withGroup.RequestedProfileId);
        Assert.Equal("scripts/build.sh", Assert.Single(withGroup.ChangedPaths).Path);
        Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(withGroup));
        var reread = EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(withGroup));
        Assert.Equal(withGroup.PlanDigest, reread.PlanDigest);
        Assert.Equal(Group, Assert.Single(Assert.Single(reread.Profile.Producers).Test!.Projects).Group);
    }

    [Fact]
    public void GroupInAnUnselectedProfile_ShouldStillRequireContractOnePointTwo()
    {
        var grouped = CreateProducer(new EvidenceTestProject(ProjectPath) { Group = Group }) with { Id = "grouped" };
        var policy = CreatePolicy(CreateProducer());
        policy = policy with
        {
            Profiles =
            [
                .. policy.Profiles,
                new EvidenceProfile(
                    "other",
                    EvidenceProfileScope.Targeted,
                    [],
                    [grouped],
                    [new EvidenceObligation("grouped-complete", "tooling", "The group ran and passed.", [grouped.Id], EvidenceTestProducerContract.AssertionId)]),
            ],
        };

        var plan = new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath("scripts/build.sh")]);

        Assert.Equal("tests", plan.Profile.Id);
        Assert.Equal("1.2", plan.ContractVersion);
        Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(plan));
    }

    [Fact]
    public void NamedPlanWithAGroup_ShouldStayANamedContractOnePointTwoPlan()
    {
        var plan = new EvidencePlanner().ResolveProfile(
            CreatePolicy(CreateProducer(new EvidenceTestProject(ProjectPath) { Group = Group })),
            "tests");

        Assert.Equal("1.2", plan.ContractVersion);
        Assert.Equal("tests", plan.RequestedProfileId);
        Assert.Empty(plan.ChangedPaths);
        Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(plan));
        Assert.Equal(plan.PlanDigest, EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(plan)).PlanDigest);
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.1")]
    public void GroupPlanRelabelledAsAnEarlierContract_ShouldBeRejected(string version)
    {
        var relabelled = Resolve(CreateProducer(new EvidenceTestProject(ProjectPath) { Group = Group })) with { ContractVersion = version };

        Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(relabelled));
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(relabelled)));
    }

    [Fact]
    public void ChangedPathPlanWithoutAGroup_ShouldNotBeAcceptedAsContractOnePointTwo()
    {
        var relabelled = Resolve(CreateProducer()) with { ContractVersion = "1.2" };

        Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(relabelled));
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(relabelled)));
    }

    [Fact]
    public void ReceiptSlotSizeFloor_ShouldAddTwoHundredFiftySixBytesPerGroupEntry()
    {
        var plain = new EvidenceTestProject(ProjectPath);
        var grouped = plain with { Group = Group };

        Assert.Equal(
            EvidenceTestProducerContract.GetMinimumReceiptBytes([plain]) + 256,
            EvidenceTestProducerContract.GetMinimumReceiptBytes([grouped]));
    }

    [Theory]
    [InlineData('é')]
    [InlineData('a')]
    public void ReceiptSlotSizeFloor_ShouldHoldTheSerializedReceiptForThirtyTwoMaximumLengthGroupEntries(char fill)
    {
        var projects = Enumerable.Range(0, 32)
            .Select(index => new EvidenceTestProject($"{index:D2}" + new string(fill, 503) + ".csproj") { Group = new string('g', 64) })
            .ToArray();
        var outcomes = projects
            .Select(static project => new TestProjectOutcome(
                project.Path,
                new string('f', 64),
                int.MaxValue,
                new TestRunCounts(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue),
                TestRunReason.MultiTargetUnsupported,
                "ListingShapeUnrecognized",
                "discover",
                [],
                null)
            {
                Group = project.Group,
                SelectionSha256 = new string('f', 64),
            })
            .ToArray();

        Assert.True(TestEvidenceProducer.SerializeReceipt(outcomes).Length <= EvidenceTestProducerContract.GetMinimumReceiptBytes(projects));
    }

    private static void AssertCode(EvidenceProducerDeclaration producer, string code, string messageOrActionFragment)
    {
        var exception = Assert.Throws<EvidencePlanningException>(() => EvidencePlanner.ValidatePolicy(CreatePolicy(producer)));

        Assert.Equal(code, exception.Code);
        Assert.Contains(messageOrActionFragment, exception.Message + " " + exception.Fix, StringComparison.Ordinal);
    }

    private static EvidencePlan Resolve(EvidenceProducerDeclaration producer) =>
        new EvidencePlanner().Resolve(CreatePolicy(producer), [new NormalizedDiffPath("scripts/build.sh")]);

    private static EvidenceProducerDeclaration CreateProducer(params EvidenceTestProject[] projects) =>
        new(
            "release-tooling-tests",
            EvidenceTestProducerContract.Kind,
            "1.0.0",
            [],
            [EvidenceTestProducerContract.AssertionId],
            [new EvidenceArtifactSlot(EvidenceTestProducerContract.ReceiptSlotLogicalName, "test", EvidenceTestProducerContract.ReceiptMediaType, true, 65536)],
            900)
        {
            Test = new EvidenceTestDeclaration(projects.Length == 0 ? [new EvidenceTestProject(ProjectPath)] : projects),
        };

    private static EvidencePolicy CreatePolicy(EvidenceProducerDeclaration producer) => new(
        "sample",
        "1",
        "tests",
        [
            new EvidenceProfile(
                "tests",
                EvidenceProfileScope.Targeted,
                [],
                [producer],
                [new EvidenceObligation("tests-complete", "tooling", "Selected tests ran and passed.", [producer.Id], EvidenceTestProducerContract.AssertionId)]),
        ],
        []);

    /// <summary>The project entry shape of readers released before groups: <c>Filter</c> is a string.</summary>
    private sealed record ReleasedTestProject(string Path)
    {
        public string? Filter { get; init; }

        public int? MinimumTests { get; init; }
    }
}
