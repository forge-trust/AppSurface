using System.Text;
using System.Text.Json;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class RepositoryEvidenceWorkflowTests : IDisposable
{
    private const string StoragePath = "tools/ForgeTrust.AppSurface.Evidence.Validation/PackedStorageProducer.cs";
    private const string ConsumerPath = "tools/ForgeTrust.AppSurface.Evidence.Validation/InstalledConsumerProducer.cs";
    private const string PolicyPath = ".github/evidence.policy.json";
    private const string KeycloakTestPath = "Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/RealmClientCaptureTests.cs";
    private const string KeycloakReplayPath = "tests/keycloak-identity-feasibility/package-consumer/Program.cs";
    private readonly string _repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
    private readonly string _temporaryRoot = Directory.CreateTempSubdirectory("repository-evidence-workflow-tests-").FullName;
    private string CheckedInPolicyPath => TestPathUtils.PathUnder(_repository, PolicyPath);

    public static TheoryData<string[], string, string[]> SelectionCases => new()
    {
        { ["docs/installation.md"], "no-evidence", [] },
        { ["docs/README.md"], "no-evidence", [] },
        { ["guides/README.md"], "no-evidence", [] },
        { ["tests/README.md"], "coverage", ["solution-coverage"] },
        { ["tests/Shared/TestConfigurationReload.cs"], "native-acceptance",
            ["installed-consumer", "package-checks", "packed-storage", "solution-coverage"] },
        { ["tests/Shared/TestHostConfiguration.cs"], "native-acceptance",
            ["installed-consumer", "package-checks", "packed-storage", "solution-coverage"] },
        { ["Aspire/Example.Tests/README.md"], "coverage", ["solution-coverage"] },
        { [StoragePath], "storage", ["packed-storage", "solution-coverage"] },
        { [ConsumerPath], "consumer", ["installed-consumer", "solution-coverage"] },
        { [StoragePath, ConsumerPath], "combined-", ["installed-consumer", "packed-storage", "solution-coverage"] },
        { ["src/new-feature.cs"], "code", ["solution-coverage", "package-checks"] },
        { ["Web/Example.Tests/ExampleTests.cs"], "coverage", ["solution-coverage"] },
        { ["Web/Example.Tests/README.md"], "coverage", ["solution-coverage"] },
        { ["Web/Example/README.md"], "packages", ["package-checks"] },
        { ["Web/Example/Example.cs"], "code", ["solution-coverage", "package-checks"] },
        { ["Durable/ForgeTrust.AppSurface.Durable.Templates/content/durable-worker/tests/AppSurfaceDurableWorker.Tests/FirstDurableWorkTests.cs"], "code", ["solution-coverage", "package-checks"] },
        { ["Durable/ForgeTrust.AppSurface.Durable.Templates/content/durable-worker/tests/AppSurfaceDurableWorker.Tests/AppSurfaceDurableWorker.Tests.csproj"], "code", ["solution-coverage", "package-checks"] },
    };

    [Theory]
    [MemberData(nameof(SelectionCases))]
    public async Task Plan_WritesSelectionForCheckedInPolicy(string[] paths, string expectedProfile, string[] expectedProducers)
    {
        var planned = await PlanAsync(paths);

        if (expectedProfile.EndsWith("-", StringComparison.Ordinal)) Assert.StartsWith(expectedProfile, planned.Plan.Profile.Id);
        else Assert.Equal(expectedProfile, planned.Plan.Profile.Id);
        Assert.Equal(expectedProducers.OrderBy(id => id, StringComparer.Ordinal),
            planned.Plan.Profile.Producers.Select(producer => producer.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.Equal(planned.Plan.PlanDigest,
            EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(Path.Join(planned.Output, "evidence-plan.json"))).PlanDigest);
        var requiresPackage = expectedProducers.Any(id => id is "packed-storage" or "installed-consumer");
        using var selection = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(planned.Output, "selection.json")));
        Assert.Equal(requiresPackage, selection.RootElement.GetProperty("requiresPackage").GetBoolean());
        var expectedNativeCoverage = expectedProducers.Contains("solution-coverage", StringComparer.Ordinal)
            && expectedProducers.Any(id => id != "solution-coverage");
        Assert.Equal(expectedNativeCoverage, selection.RootElement.GetProperty("requiresNativeCoverage").GetBoolean());
    }

    [Theory]
    [InlineData("tests/README.md", true, false)]
    [InlineData("docs/README.md", false, false)]
    [InlineData("src/new-feature.cs", true, true)]
    public async Task CoverageScopeSelection_RequiresNativeFanInOnlyWhenRootPlanHasAnotherProducer(
        string path,
        bool expectedCoverage,
        bool expectedNativeCoverage)
    {
        var planned = await PlanAsync([path], scope: "coverage");
        using var selection = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(planned.Output, "selection.json")));

        Assert.Equal(expectedCoverage, selection.RootElement.GetProperty("requiresCoverage").GetBoolean());
        Assert.Equal(expectedNativeCoverage, selection.RootElement.GetProperty("requiresNativeCoverage").GetBoolean());
    }

    [Theory]
    [InlineData("pull_request", "src/new-feature.cs", true, true, false)]
    [InlineData("pull_request", KeycloakTestPath, true, true, true)]
    [InlineData("pull_request", "tests/README.md", false, false, false)]
    [InlineData("pull_request", KeycloakReplayPath, false, false, false)]
    [InlineData("push", "Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/realm-ready/WorkerCommands.cs", true, true, true)]
    [InlineData("push", KeycloakTestPath, true, true, true)]
    [InlineData("push", KeycloakReplayPath, true, true, true)]
    [InlineData("push", "tests/keycloak-identity-feasibility-other/Program.cs", false, false, false)]
    [InlineData("push", "src/new-feature.cs", true, false, false)]
    [InlineData("workflow_dispatch", KeycloakTestPath, true, false, false)]
    [InlineData("workflow_dispatch", "src/new-feature.cs", true, false, false)]
    public async Task CoveragePlan_EmitsHostedRoutingBooleans(string eventValue, string path,
        bool requiresNativeCoverage, bool useV3FanIn, bool includeKeycloakNativeCoverage)
    {
        const string eventName = "GITHUB_EVENT_NAME";
        var previous = Environment.GetEnvironmentVariable(eventName);
        try
        {
            Environment.SetEnvironmentVariable(eventName, eventValue);
            var inventory = await WritePathsAsync([new(path)]);
            var planned = await PlanAsync(inventory, CheckedInPolicyPath, "coverage", fullCoverage: eventValue != "pull_request");
            using var selection = JsonDocument.Parse(await File.ReadAllTextAsync(
                TestPathUtils.PathUnder(planned.Output, "selection.json")));

            Assert.True(selection.RootElement.GetProperty("requiresSolutionCoverage").GetBoolean());
            Assert.Equal(new EvidenceCoverageGateRequirements(95, 85, 95, 85, "codecov", 0.5m),
                Assert.Single(planned.Plan.Profile.Producers).CoverageGate);
            Assert.Equal(requiresNativeCoverage, selection.RootElement.GetProperty("requiresNativeCoverage").GetBoolean());
            Assert.Equal(useV3FanIn, selection.RootElement.GetProperty("useV3FanIn").GetBoolean());
            Assert.Equal(includeKeycloakNativeCoverage, selection.RootElement.GetProperty("includeKeycloakNativeCoverage").GetBoolean());
        }
        finally
        {
            Environment.SetEnvironmentVariable(eventName, previous);
        }
    }

    [Theory]
    [InlineData("Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedRun.cs", null, true)]
    [InlineData("Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/AppSurfaceKeycloakLinuxArm64WorkerTests.cs", null, true)]
    [InlineData("Auth/ForgeTrust.AppSurface.Auth.Keycloak/KeycloakVolumeIncarnation.cs", null, true)]
    [InlineData(KeycloakTestPath, null, true)]
    [InlineData("examples/auth-aspire-keycloak-apphost/Program.cs", null, true)]
    [InlineData("src/Relocated.cs", "Auth/ForgeTrust.AppSurface.Auth.Keycloak/Relocated.cs", true)]
    [InlineData("Auth/ForgeTrust.AppSurface.Auth.KeycloakLegacy/Worker.cs", null, false)]
    [InlineData("Other/Worker.Tests/WorkerTests.cs", null, false)]
    public async Task CoverageSelectionAddsArm64LanesOnlyForKeycloakPaths(string path, string? previousPath, bool expected)
    {
        var inventory = await WritePathsAsync([new(path, previousPath is null ? "modified" : "renamed", previousPath)]);
        var planned = await PlanAsync(inventory, CheckedInPolicyPath, "coverage");
        using var selection = JsonDocument.Parse(await File.ReadAllTextAsync(
            TestPathUtils.PathUnder(planned.Output, "selection.json")));

        Assert.True(selection.RootElement.GetProperty("requiresCoverage").GetBoolean());
        Assert.Equal(expected, selection.RootElement.GetProperty("requiresKeycloakNativeCoverage").GetBoolean());
        if (expected)
        {
            Assert.True(selection.RootElement.GetProperty("requiresNativeCoverage").GetBoolean());
            Assert.True(selection.RootElement.GetProperty("requiresSolutionCoverage").GetBoolean());
            Assert.False(selection.RootElement.GetProperty("requiresScopedCoverage").GetBoolean());
        }
        var coverage = Assert.Single(planned.Plan.Profile.Producers);
        Assert.Equal(new EvidenceCoverageGateRequirements(95, 85, 95, 85, "codecov", 0.5m), coverage.CoverageGate);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("coverage")]
    [InlineData("native")]
    [InlineData("packages")]
    public async Task ToolManifestOnlySelection_UsesDirectCoverageWithoutDroppingProducersOrThresholds(string scope)
    {
        const string manifest = ".config/dotnet-tools.json";
        const string entry = "releases/unreleased.entries/2026-11-07-tool-update.md";
        var baseline = RepositoryEvidenceWorkflow.ResolveScope(ReadCheckedInPolicy(), [new(manifest)], scope);
        foreach (var inventory in new[]
                 {
                     new[] { new NormalizedDiffPath(manifest) },
                     [new(manifest), new(entry, "added")],
                 })
        {
            var paths = await WritePathsAsync(inventory);
            var planned = await PlanAsync(paths, CheckedInPolicyPath, scope);
            using var selection = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(planned.Output, "selection.json")));

            Assert.False(selection.RootElement.GetProperty("requiresNativeCoverage").GetBoolean());
            Assert.Equal(scope is "all" or "coverage", selection.RootElement.GetProperty("requiresCoverage").GetBoolean());
            Assert.Equal(baseline.Profile.Producers.OrderBy(producer => producer.Id, StringComparer.Ordinal)
                    .Select(producer => EvidenceDigest.CanonicalSha256(producer)),
                planned.Plan.Profile.Producers.OrderBy(producer => producer.Id, StringComparer.Ordinal)
                    .Select(producer => EvidenceDigest.CanonicalSha256(producer)));
            Assert.Equal(baseline.Profile.Obligations.OrderBy(obligation => obligation.Id, StringComparer.Ordinal)
                    .Select(obligation => EvidenceDigest.CanonicalSha256(obligation)),
                planned.Plan.Profile.Obligations.OrderBy(obligation => obligation.Id, StringComparer.Ordinal)
                    .Select(obligation => EvidenceDigest.CanonicalSha256(obligation)));
            if (scope == "all")
            {
                Assert.Equal(["installed-consumer", "package-checks", "packed-storage", "solution-coverage"],
                    planned.Plan.Profile.Producers.Select(producer => producer.Id).Order(StringComparer.Ordinal));
            }
            if (scope is "all" or "coverage")
            {
                var coverage = Assert.Single(planned.Plan.Profile.Producers, producer => producer.Id == "solution-coverage");
                Assert.Equal(new EvidenceCoverageGateRequirements(95, 85, 95, 85, "codecov", 0.5m), coverage.CoverageGate);
            }
        }
    }

    [Theory]
    [InlineData("src/feature.cs", "modified", null)]
    [InlineData("src/Feature.Tests/Tests.cs", "modified", null)]
    [InlineData(".github/evidence.policy.json", "modified", null)]
    [InlineData("docs/guide.md", "modified", null)]
    [InlineData(".config/other.json", "modified", null)]
    [InlineData("assets/new-format.bin", "added", null)]
    [InlineData(".config/dotnet-tools.json", "added", null)]
    [InlineData("releases/unreleased.entries/2026-11-07-tool-update.md", "modified", null)]
    [InlineData("releases/unreleased.entries/2026-11-07-tool-update.md", "deleted", null)]
    [InlineData("releases/unreleased.entries/2026-11-07-tool-update.md", "renamed", "src/feature.cs")]
    [InlineData("releases/unreleased.entries/2026-11-07-tool-update.md", "copied", "src/feature.cs")]
    [InlineData("releases/unreleased.entries/nested/note.md", "added", null)]
    [InlineData("releases/unreleased.entries/recipe.json", "added", null)]
    [InlineData("releases/unreleased.entries/note.MD", "added", null)]
    public async Task ToolManifestMixedSelection_RetainsNativeCoverage(string path, string kind, string? previousPath)
    {
        var paths = await WritePathsAsync([new(".config/dotnet-tools.json"), new(path, kind, previousPath)]);
        var planned = await PlanAsync(paths, CheckedInPolicyPath, "coverage");
        using var selection = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(planned.Output, "selection.json")));

        Assert.True(selection.RootElement.GetProperty("requiresNativeCoverage").GetBoolean());
        Assert.True(selection.RootElement.GetProperty("requiresCoverage").GetBoolean());
    }

    [Theory]
    [InlineData("added", null)]
    [InlineData("deleted", null)]
    [InlineData("renamed", "src/feature.cs")]
    [InlineData("copied", "src/feature.cs")]
    [InlineData("modified", "src/feature.cs")]
    public async Task ToolManifestNonUpdateSelection_RetainsNativeCoverage(string kind, string? previousPath)
    {
        var paths = await WritePathsAsync([new(".config/dotnet-tools.json", kind, previousPath)]);
        var planned = await PlanAsync(paths, CheckedInPolicyPath);
        using var selection = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(planned.Output, "selection.json")));

        Assert.True(selection.RootElement.GetProperty("requiresNativeCoverage").GetBoolean());
    }

    [Theory]
    [InlineData("coverage", new[] { "solution-coverage" })]
    [InlineData("packages", new[] { "package-checks" })]
    [InlineData("native", new[] { "installed-consumer", "packed-storage" })]
    public async Task ScopedPlans_AcceptLongChangedPathsAndRetainCanonicalInventory(string scope, string[] expectedProducers)
    {
        const string path = "Durable/ForgeTrust.AppSurface.Durable.Templates/content/durable-worker/tests/AppSurfaceDurableWorker.Tests/FirstDurableWorkTests.cs";
        Assert.True(path.Length > 128);

        var planned = await PlanAsync([path, PolicyPath], scope: scope);

        Assert.Equal(expectedProducers, planned.Plan.Profile.Producers.Select(producer => producer.Id).Order(StringComparer.Ordinal));
        Assert.Equal(2, planned.Plan.ChangedPaths.Count);
        Assert.Contains(planned.Plan.ChangedPaths, changed => changed.Path == path);
        Assert.Equal(planned.Plan.PlanDigest, new EvidencePlanner().Resolve(planned.Plan.PolicySnapshot!, planned.Plan.ChangedPaths).PlanDigest);
    }

    [Theory]
    [InlineData(".github/evidence.policy.json")]
    [InlineData("tools/ForgeTrust.AppSurface.Evidence.Validation/RepositoryEvidenceWorkflow.cs")]
    [InlineData("tools/ForgeTrust.AppSurface.Evidence.Validation/RepositoryPackageProjectPaths.cs")]
    public async Task PolicyAndWorkflowEdits_UseConservativeProfile(string path)
    {
        var planned = await PlanAsync([path]);

        Assert.Equal("native-acceptance", planned.Plan.Profile.Id);
        Assert.Contains(path == ".github/evidence.policy.json" ? "conservative:native-acceptance" : "evidence-tool", planned.Plan.MatchedRuleIds);
        Assert.Equal(["installed-consumer", "package-checks", "packed-storage", "solution-coverage"],
            planned.Plan.Profile.Producers.Select(producer => producer.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task RenameFromCodeToDocs_RetainsCodeEvidence()
    {
        var paths = await WritePathsAsync([
            new NormalizedDiffPath("docs/feature-guide.md", "renamed", "src/feature.cs"),
        ]);
        var output = NewPath("rename-plan");
        var options = PlanRequest(paths, CheckedInPolicyPath, output);

        await RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None);

        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(Path.Join(output, "evidence-plan.json")));
        Assert.Equal(["package-checks", "solution-coverage"], plan.Profile.Producers.Select(p => p.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.Contains("source-code", plan.MatchedRuleIds);
    }

    [Fact]
    public async Task TestOnlyCodeSelectsCoverageAndMixedCoveragePackageUnionIsDeterministic()
    {
        var test = await PlanAsync(["tests/Coverage.Tests/ExampleTests.cs"]);
        Assert.Equal(["solution-coverage"], test.Plan.Profile.Producers.Select(producer => producer.Id));
        var routedTest = await PlanAsync(["Aspire/ForgeTrust.AppSurface.Aspire.Tests/ExampleTests.cs"]);
        Assert.Equal(["scoped-tests-aspire-tests"], routedTest.Plan.Profile.Producers.Select(producer => producer.Id));

        var first = await PlanAsync(["src/new-feature.cs", "docs/guide.md"]);
        var second = await PlanAsync(["docs/guide.md", "src/new-feature.cs"]);
        Assert.Equal(first.Plan.Profile.Id, second.Plan.Profile.Id);
        Assert.Equal(first.Plan.PlanDigest, second.Plan.PlanDigest);
        Assert.Equal(["package-checks", "solution-coverage"], first.Plan.Profile.Producers.Select(p => p.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task UnknownPathAndPolicySelfChangeSelectAllFourProducers()
    {
        var unknown = await PlanAsync(["assets/new-format.bin"]);
        Assert.Equal(["installed-consumer", "package-checks", "packed-storage", "solution-coverage"],
            unknown.Plan.Profile.Producers.Select(p => p.Id).OrderBy(id => id, StringComparer.Ordinal));
        var rootPolicy = await PlanAsync([PolicyPath]);
        Assert.Equal(unknown.Plan.Profile.Producers.Select(p => p.Id).OrderBy(id => id, StringComparer.Ordinal),
            rootPolicy.Plan.Profile.Producers.Select(p => p.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task ScopeProjectionSelectsOnlyRequestedLaneAndKeepsConservativeFallback()
    {
        var policy = ReadCheckedInPolicy();
        var paths = new[] { new NormalizedDiffPath("src/new-feature.cs") };
        var coverage = RepositoryEvidenceWorkflow.ResolveScope(policy, paths, "coverage");
        var packages = RepositoryEvidenceWorkflow.ResolveScope(policy, paths, "packages");
        var native = RepositoryEvidenceWorkflow.ResolveScope(policy, paths, "native");
        Assert.Equal(["solution-coverage"], coverage.Profile.Producers.Select(p => p.Id));
        Assert.Equal(["package-checks"], packages.Profile.Producers.Select(p => p.Id));
        Assert.Empty(native.Profile.Producers);
        Assert.False(RepositoryEvidenceWorkflow.RequiresPackage(coverage.Profile));
        Assert.False(RepositoryEvidenceWorkflow.RequiresPackage(packages.Profile));
        Assert.False(RepositoryEvidenceWorkflow.RequiresPackage(native.Profile));
        var unknown = RepositoryEvidenceWorkflow.ResolveScope(policy, [new NormalizedDiffPath("unknown/input.bin")], "native");
        Assert.Equal(["installed-consumer", "packed-storage"], unknown.Profile.Producers.Select(p => p.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.True(RepositoryEvidenceWorkflow.RequiresPackage(unknown.Profile));
    }

    [Theory]
    [InlineData("native", new[] { "installed-consumer", "packed-storage" })]
    [InlineData("coverage", new[] { "solution-coverage" })]
    [InlineData("packages", new[] { "package-checks" })]
    public async Task PolicyFileEditsRetainMandatoryProducersInEveryScope(string scope, string[] expected)
    {
        var policy = ReadCheckedInPolicy();
        var plan = RepositoryEvidenceWorkflow.ResolveScope(policy, [new NormalizedDiffPath(PolicyPath)], scope);

        Assert.Equal(expected, plan.Profile.Producers.Select(producer => producer.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task PolicyPathCannotSelectANarrowerProfile_ThroughCurrentOrPreviousPath()
    {
        var policy = ReadCheckedInPolicy();
        var currentPolicyDowngrade = policy with
        {
            Rules = policy.Rules
                .Select(rule => rule.Id == "consumer-producer" ? rule with { ProfileId = "storage" } : rule)
                .Append(new EvidencePolicyRule("policy-self-selection", PolicyPath, "storage"))
                .ToArray(),
        };
        var currentPaths = new[]
        {
            new NormalizedDiffPath(PolicyPath),
            new NormalizedDiffPath(ConsumerPath),
        };
        Assert.Equal("storage", new EvidencePlanner().Resolve(currentPolicyDowngrade, currentPaths).Profile.Id);
        var currentPolicy = await WritePolicyAsync(currentPolicyDowngrade);
        var currentPathFile = await WritePathsAsync(currentPaths);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.RunAsync(
            PlanRequest(currentPathFile, currentPolicy, NewPath("policy-current-plan")), CancellationToken.None));

        var previousPolicyDowngrade = policy with
        {
            Rules = policy.Rules.Append(new EvidencePolicyRule("policy-self-selection", PolicyPath, "no-evidence")).ToArray(),
        };
        var previousPolicy = await WritePolicyAsync(previousPolicyDowngrade);
        var previousPathFile = await WritePathsAsync([
            new NormalizedDiffPath("docs/moved-guide.md", "renamed", PolicyPath),
        ]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.RunAsync(
            PlanRequest(previousPathFile, previousPolicy, NewPath("policy-previous-plan")), CancellationToken.None));
    }

    [Fact]
    public async Task EmptyChangedPaths_AreRejected()
    {
        var paths = await WritePathsAsync([]);

        await Assert.ThrowsAsync<EvidencePlanningException>(() => RepositoryEvidenceWorkflow.RunAsync(
            PlanRequest(paths, CheckedInPolicyPath, NewPath("empty-plan")), CancellationToken.None));
    }

    [Fact]
    public async Task InvalidPolicyAndProducerDeclarations_AreRejected()
    {
        var paths = await WritePathsAsync([new NormalizedDiffPath("src/new-feature.cs")]);

        var emptyConservative = await WritePolicyAsync(ReadCheckedInPolicy() with { ConservativeProfileId = "no-evidence" });
        await Assert.ThrowsAsync<EvidencePlanningException>(() => RepositoryEvidenceWorkflow.RunAsync(
            PlanRequest(paths, emptyConservative, NewPath("invalid-policy-plan")), CancellationToken.None));

        var unknownProducer = RenameProducerEverywhere(ReadCheckedInPolicy(), "packed-storage", "future-native-producer");
        var unknownProducerPath = await WritePolicyAsync(unknownProducer);
        await Assert.ThrowsAsync<ArgumentException>(() => RepositoryEvidenceWorkflow.RunAsync(
            PlanRequest(paths, unknownProducerPath, NewPath("unknown-producer-plan")), CancellationToken.None));

        var policy = ReadCheckedInPolicy();
        var weakenedProfiles = policy.Profiles.Select(profile => profile.Id == "storage"
            ? profile with { Producers = profile.Producers.Select(producer => producer.Id == "packed-storage" ? producer with { TimeoutSeconds = 599 } : producer).ToArray() }
            : profile).ToArray();
        var weakened = await WritePolicyAsync(policy with { Profiles = weakenedProfiles });
        var storagePaths = await WritePathsAsync([new NormalizedDiffPath(StoragePath)]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.RunAsync(
            PlanRequest(storagePaths, weakened, NewPath("weakened-plan")), CancellationToken.None));
    }

    [Fact]
    public async Task ConservativeProfileMustContainBothRegisteredProducers()
    {
        var policy = ReadCheckedInPolicy();
        var storage = policy.Profiles.Single(profile => profile.Id == "storage");
        var narrowedProfiles = policy.Profiles.Select(profile => profile.Id == policy.ConservativeProfileId
            ? storage with { Id = policy.ConservativeProfileId }
            : profile).ToArray();
        var narrowedPolicy = await WritePolicyAsync(policy with { Profiles = narrowedProfiles });
        var paths = await WritePathsAsync([new NormalizedDiffPath("src/new-feature.cs")]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.RunAsync(
            PlanRequest(paths, narrowedPolicy, NewPath("narrowed-conservative-plan")), CancellationToken.None));
    }

    [Fact]
    public async Task RunLocalAsync_RejectsNonRunBeforeCreatingOutput()
    {
        var paths = await WritePathsAsync([new NormalizedDiffPath("README.md")]);
        var output = NewPath("local-plan-rejected");
        var options = PlanRequest(paths, CheckedInPolicyPath, output);
        var execution = new RepositoryEvidenceWorkflow.LocalExecutionContext(
            _ => Task.CompletedTask, new LocalEvidenceOutput.ManagedRun(null));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            RepositoryEvidenceWorkflow.RunLocalAsync(options, CancellationToken.None, execution));

        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void LocalExecutionContext_RequiresSourceVerificationAndManagedRun()
    {
        Assert.Throws<ArgumentNullException>("verifySourceAsync", () =>
            new RepositoryEvidenceWorkflow.LocalExecutionContext(null!, new LocalEvidenceOutput.ManagedRun(null)));
        Assert.Throws<ArgumentNullException>("managedRun", () =>
            new RepositoryEvidenceWorkflow.LocalExecutionContext(_ => Task.CompletedTask, null!));
    }

    [Fact]
    public async Task RunLocalAsync_ReturnsUnpublishedCandidateAndFinalizerStagesThenPromotes()
    {
        var paths = await WritePathsAsync([new NormalizedDiffPath("README.md")]);
        var planned = await PlanAsync(paths, CheckedInPolicyPath);
        var output = NewPath("local-no-evidence-run");
        var manifestPath = TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ManifestFileName);
        var managedRun = new LocalEvidenceOutput.ManagedRun(null);
        var sourceChecks = 0;
        var inputChecks = 0;
        var inputDigest = EvidenceDigest.Sha256("local evidence inputs"u8);
        var execution = new RepositoryEvidenceWorkflow.LocalExecutionContext(async cancellationToken =>
        {
            sourceChecks++;
            Assert.Equal(1, inputChecks);
            var staged = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
                await File.ReadAllBytesAsync(manifestPath, cancellationToken));
            Assert.Equal(EvidenceClaimKind.ObservationOnly, staged.ClaimKind);
            Assert.Equal(EvidenceClaimEligibility.Informational, staged.Eligibility);
        }, managedRun);
        var options = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, RepositoryEvidenceOutputLayout.PlanFileName),
            Output = output,
        };

        var candidate = await RepositoryEvidenceWorkflow.RunLocalAsync(options, CancellationToken.None, execution);

        Assert.Equal(EvidenceClaimKind.NoEvidenceRequired, candidate.ClaimKind);
        Assert.False(File.Exists(manifestPath));
        Assert.False(managedRun.CleanupUnconfirmed);

        var reusableInputDigest = await RepositoryEvidenceWorkflow.FinalizeLocalManifestAsync(planned.Plan, candidate, output,
            execution, CancellationToken.None, verifyInputsAsync: async cancellationToken =>
            {
                Assert.Equal(0, sourceChecks);
                var staged = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
                    await File.ReadAllBytesAsync(manifestPath, cancellationToken));
                Assert.Equal(EvidenceClaimKind.ObservationOnly, staged.ClaimKind);
                inputChecks++;
                return inputDigest;
            });

        var published = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(await File.ReadAllBytesAsync(manifestPath));
        Assert.Equal(candidate.ManifestDigest, published.ManifestDigest);
        Assert.Equal(EvidenceClaimEligibility.PullRequestGate, published.Eligibility);
        Assert.Equal(1, sourceChecks);
        Assert.Equal(1, inputChecks);
        Assert.Equal(inputDigest, reusableInputDigest);
    }

    [Fact]
    public async Task FinalizeLocalManifestAsync_LeavesObservationOnlyWhenCleanupIsUnconfirmedAndSummaryIsUnavailable()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var output = NewPath("cleanup-unconfirmed-finalization");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SummaryFileName));
        var managedRun = new LocalEvidenceOutput.ManagedRun(null);
        managedRun.BeginHostExecution();
        var sourceChecked = false;
        var execution = new RepositoryEvidenceWorkflow.LocalExecutionContext(_ =>
        {
            sourceChecked = true;
            return Task.CompletedTask;
        }, managedRun);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryEvidenceWorkflow.FinalizeLocalManifestAsync(
                evidence.Plan, evidence.Manifest, output, execution, CancellationToken.None));

        var staged = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(await File.ReadAllBytesAsync(
            TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ManifestFileName)));
        Assert.Equal(EvidenceClaimKind.ObservationOnly, staged.ClaimKind);
        Assert.False(sourceChecked);
        Assert.Contains("cleanup is confirmed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinalizeLocalManifestAsync_DoesNotReportDowngradeWhenInitialStageFails()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        Assert.Equal(EvidenceClaimEligibility.PullRequestGate, evidence.Manifest.Eligibility);
        var output = Directory.CreateDirectory(NewPath("initial-stage-fails")).FullName;
        var manifestPath = TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ManifestFileName);
        Directory.CreateDirectory(manifestPath);
        var summaryPath = TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SummaryFileName);
        await File.WriteAllTextAsync(summaryPath, "Evidence run summary.\n");
        var execution = new RepositoryEvidenceWorkflow.LocalExecutionContext(
            _ => Task.CompletedTask, new LocalEvidenceOutput.ManagedRun(null));

        var failure = await Record.ExceptionAsync(() => RepositoryEvidenceWorkflow.FinalizeLocalManifestAsync(
            evidence.Plan, evidence.Manifest, output, execution, CancellationToken.None));

        Assert.True(failure is IOException or UnauthorizedAccessException, $"Expected the first manifest stage to fail, got: {failure}");
        var summary = await File.ReadAllTextAsync(summaryPath);
        Assert.Contains("Local evidence verification failed; rerun evidence.", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Claim downgraded to ObservationOnly", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinalizeLocalManifestAsync_DoesNotReportDowngradeForObservationOnlyCandidate()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var candidate = EvidenceManifestBuilder.Build(evidence.Plan, evidence.Manifest.ProducerResults, observationOnly: true);
        var output = Directory.CreateDirectory(NewPath("observation-only-candidate")).FullName;
        var summaryPath = TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SummaryFileName);
        await File.WriteAllTextAsync(summaryPath, "Evidence run summary.\n");
        var sourceChecked = false;
        var execution = new RepositoryEvidenceWorkflow.LocalExecutionContext(_ =>
        {
            sourceChecked = true;
            return Task.CompletedTask;
        }, new LocalEvidenceOutput.ManagedRun(null));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryEvidenceWorkflow.FinalizeLocalManifestAsync(
                evidence.Plan, candidate, output, execution, CancellationToken.None));

        Assert.Contains("gate-eligible complete evidence", failure.Message, StringComparison.Ordinal);
        Assert.False(sourceChecked);
        var persisted = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(await File.ReadAllBytesAsync(
            TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ManifestFileName)));
        Assert.Equal(candidate.ManifestDigest, persisted.ManifestDigest);
        Assert.Equal(EvidenceClaimKind.ObservationOnly, persisted.ClaimKind);
        var summary = await File.ReadAllTextAsync(summaryPath);
        Assert.Contains("Local evidence verification failed; rerun evidence.", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Claim downgraded to ObservationOnly", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinalizeLocalManifestAsync_RequiresExecutionContextBeforeCreatingOutput()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var output = NewPath("finalization-without-execution-context");

        await Assert.ThrowsAsync<ArgumentNullException>("execution", () =>
            RepositoryEvidenceWorkflow.FinalizeLocalManifestAsync(
                evidence.Plan, evidence.Manifest, output, null!, CancellationToken.None));

        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task FinalizeLocalManifestAsync_KeepsObservationOnlyWhenPromotionIsCanceled()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var output = NewPath("promotion-canceled");
        Directory.CreateDirectory(output);
        CopySyntheticArtifactsToOutput(evidence, output);

        var manifestPath = TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ManifestFileName);
        using var cancellation = new CancellationTokenSource();
        var managedRun = new LocalEvidenceOutput.ManagedRun(null);
        var execution = new RepositoryEvidenceWorkflow.LocalExecutionContext(_ =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        }, managedRun);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RepositoryEvidenceWorkflow.FinalizeLocalManifestAsync(
                evidence.Plan, evidence.Manifest, output, execution, cancellation.Token));

        var staged = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(await File.ReadAllBytesAsync(manifestPath));
        Assert.Equal(EvidenceClaimKind.ObservationOnly, staged.ClaimKind);
        Assert.Empty(Directory.EnumerateFiles(output, RepositoryEvidenceOutputLayout.ManifestFileName + ".*.tmp"));
    }

    [Fact]
    public async Task FinalizeLocalManifestAsync_RemovesTemporaryManifestWhenPromotionFails()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var output = NewPath("promotion-fails");
        Directory.CreateDirectory(output);
        CopySyntheticArtifactsToOutput(evidence, output);

        var manifestPath = TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ManifestFileName);
        byte[] stagedBytes = [];
        var execution = new RepositoryEvidenceWorkflow.LocalExecutionContext(async cancellationToken =>
        {
            stagedBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken);
            File.Delete(manifestPath);
            Directory.CreateDirectory(manifestPath);
        }, new LocalEvidenceOutput.ManagedRun(null));

        var failure = await Record.ExceptionAsync(() =>
            RepositoryEvidenceWorkflow.FinalizeLocalManifestAsync(
                evidence.Plan, evidence.Manifest, output, execution, CancellationToken.None));

        Assert.True(failure is IOException or UnauthorizedAccessException, $"Expected a blocked manifest rename, got: {failure}");
        Assert.NotEmpty(stagedBytes);
        Assert.True(Directory.Exists(manifestPath));
        Assert.Empty(Directory.EnumerateFiles(output, RepositoryEvidenceOutputLayout.ManifestFileName + ".*.tmp"));
        Directory.Delete(manifestPath);
        await File.WriteAllBytesAsync(manifestPath, stagedBytes);
        var staged = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(await File.ReadAllBytesAsync(manifestPath));
        Assert.Equal(EvidenceClaimKind.ObservationOnly, staged.ClaimKind);
    }

    [Fact]
    public async Task WriteManifestAtomicallyAsync_ReportsCleanupIOExceptionAndPreservesPromotionError()
    {
        using var diagnostics = new StringWriter();
        await AssertPromotionErrorSurvivesCleanupFailureAsync(new IOException("test cleanup I/O failure"), diagnostics);
    }

    [Fact]
    public async Task WriteManifestAtomicallyAsync_ReportsCleanupAccessDeniedAndPreservesPromotionError()
    {
        using var diagnostics = new StringWriter();
        await AssertPromotionErrorSurvivesCleanupFailureAsync(
            new UnauthorizedAccessException("test cleanup access denied"), diagnostics);
    }

    [Fact]
    public async Task WriteManifestAtomicallyAsync_PreservesPromotionErrorWhenCleanupDiagnosticWriteFails()
    {
        using var diagnostics = new ThrowingCleanupDiagnosticWriter();
        await AssertPromotionErrorSurvivesCleanupFailureAsync(new IOException("test cleanup I/O failure"), diagnostics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoEvidencePlanRunAndVerify_SucceedWithoutPackageOrDotnet_AndRejectDrift(bool collectionOptions)
    {
        var paths = await WritePathsAsync([new NormalizedDiffPath("README.md")]);
        var planned = await PlanAsync(paths, CheckedInPolicyPath);
        Assert.Equal("no-evidence", planned.Plan.Profile.Id);

        var runOutput = NewPath("no-evidence-run");
        var runOptions = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = runOutput,
        };
        if (collectionOptions)
        {
            runOptions = runOptions with
            {
                CoverageCollection = NewPath("unused-collection"),
                CoverageScheduleTimings = NewPath("unused-timings.json"),
                EvidenceAttempt = 1,
            };
        }
        Assert.Equal(0, await RepositoryEvidenceWorkflow.RunAsync(runOptions, CancellationToken.None));
        var manifestPath = Path.Join(runOutput, "evidence-manifest.json");
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(await File.ReadAllBytesAsync(manifestPath));
        Assert.Equal(EvidenceClaimKind.NoEvidenceRequired, manifest.ClaimKind);
        Assert.Empty(manifest.ProducerResults);

        var verifyOptions = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Verify, CheckedInPolicyPath, paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Manifest = manifestPath,
            ArtifactRoot = TestPathUtils.PathUnder(runOutput, "artifacts"),
        };
        Assert.Equal(0, await RepositoryEvidenceWorkflow.RunAsync(verifyOptions, CancellationToken.None));

        var changedPaths = await WritePathsAsync([new NormalizedDiffPath("docs/another-guide.md")]);
        var mismatchedPlanOptions = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, changedPaths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = NewPath("changed-diff-run"),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryEvidenceWorkflow.RunAsync(mismatchedPlanOptions, CancellationToken.None));

        var changedPolicyPath = await WritePolicyAsync(ReadCheckedInPolicy() with { Version = "1.0.1" });
        var stepOutput = NewPath("step-output");
        var driftedPolicyOptions = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Verify, changedPolicyPath, paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Manifest = manifestPath,
            ArtifactRoot = TestPathUtils.PathUnder(runOutput, "artifacts"),
            GitHubOutput = stepOutput,
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryEvidenceWorkflow.RunAsync(driftedPolicyOptions, CancellationToken.None));
        var rejected = await File.ReadAllTextAsync(stepOutput);
        Assert.StartsWith("rejected_report<<", rejected);
        Assert.Contains("original plan", rejected);
        Assert.DoesNotContain("NoEvidenceRequired", rejected);
    }

    [Fact]
    public async Task Run_RegistersCoverageAndPackageProducersForMinimalRepository()
    {
        var repository = Path.Join(_temporaryRoot, "minimal-repository");
        Directory.CreateDirectory(repository);
        await File.WriteAllTextAsync(Path.Join(repository, "ForgeTrust.AppSurface.slnx"),
            "<Solution><Project Path=\"tests/Fixture.Tests/Fixture.Tests.csproj\" /></Solution>");
        var paths = await WritePathsAsync([new NormalizedDiffPath("src/feature.cs")]);
        var planned = await PlanAsync(paths, CheckedInPolicyPath);
        Assert.Equal(["package-checks", "solution-coverage"],
            planned.Plan.Profile.Producers.Select(producer => producer.Id).Order(StringComparer.Ordinal));
        var output = NewPath("minimal-repository-run");
        var options = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = output,
            Repository = repository,
            Dotnet = TestDotnetHost.Resolve(),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));

        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
            await File.ReadAllBytesAsync(Path.Join(output, "evidence-manifest.json")));
        Assert.Equal(EvidenceClaimKind.None, manifest.ClaimKind);
        Assert.Equal(["package-checks", "solution-coverage"],
            manifest.ProducerResults.Select(result => result.ProducerId).Order(StringComparer.Ordinal));
        Assert.All(manifest.ProducerResults, result => Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome));
        Assert.All(manifest.ProducerResults, result => Assert.NotEmpty(result.Artifacts ?? []));
    }

    [Fact]
    public async Task Verify_RejectsDigestValidPlanWithPolicyInconsistentProfile()
    {
        var policy = ReadCheckedInPolicy();
        var plan = new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath("README.md")]);
        var forged = plan with
        {
            Profile = policy.Profiles.Single(profile => profile.Id == "storage"),
            PlanDigest = string.Empty,
        };
        forged = forged with { PlanDigest = EvidenceDigest.CanonicalSha256(forged) };
        var manifest = EvidenceManifestBuilder.Build(forged, []);

        Assert.True(EvidenceManifestBuilder.Verify(forged, manifest));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.VerifyAsync(
            forged, manifest, NewPath("unused-artifacts"), CancellationToken.None));
    }

    [Theory]
    [InlineData(StoragePath)]
    [InlineData(ConsumerPath)]
    public async Task InvalidPackageRun_RetainsFailedManifest(string sourcePath)
    {
        var paths = await WritePathsAsync([new NormalizedDiffPath(sourcePath)]);
        var planned = await PlanAsync(paths, CheckedInPolicyPath, "native");
        var output = NewPath("invalid-package-run");
        var options = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = output,
            Scope = "native",
            Package = TestPathUtils.PathUnder(_temporaryRoot, "missing-candidate.nupkg"),
            PackageVersion = "1.0.0-test",
            SourceCommit = new string('a', 40),
            Dotnet = ExistingProcessPath(),
            Repository = _repository,
            ScratchParent = _temporaryRoot,
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));

        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
            await File.ReadAllBytesAsync(Path.Join(output, "evidence-manifest.json")));
        Assert.Equal(EvidenceClaimKind.None, manifest.ClaimKind);
        Assert.Equal(EvidenceProducerOutcome.Failed, Assert.Single(manifest.ProducerResults).Outcome);
        var summary = await File.ReadAllTextAsync(TestPathUtils.PathUnder(output, "evidence-summary.md"));
        Assert.Contains("No verified claim for `native`", summary);
        Assert.Contains("`Failed`", summary);
        Assert.DoesNotContain("TargetedComplete", summary);
    }

    [Fact]
    public async Task VerifyReport_EmptyNativeLaneDoesNotSpeakForTheWholeChange()
    {
        var planned = await PlanAsync(["src/new-feature.cs"], scope: "native");
        Assert.Empty(planned.Plan.Profile.Producers);
        Assert.NotEmpty(RepositoryEvidenceWorkflow.ResolveScope(ReadCheckedInPolicy(), planned.Plan.ChangedPaths, "all").Profile.Producers);
        var proof = NewPath("native-proof");
        var run = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, planned.Paths)
        {
            Scope = "native",
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = proof,
        };
        Assert.Equal(0, await RepositoryEvidenceWorkflow.RunAsync(run, CancellationToken.None));
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(proof, "evidence-manifest.json")));
        var report = await VerifyNativeReportAsync(planned.Plan, manifest, TestPathUtils.PathUnder(proof, "artifacts"), expectedExit: 0);
        Assert.Contains("Verified for `native` only", report);
        Assert.Contains("`NoEvidenceRequired`", report);
        Assert.Contains("Matched policy rules: `source-code`", report);
        Assert.Contains("Required producers: none", report);
        Assert.Contains("Required obligations: none", report);
    }

    [Fact]
    public async Task VerifyReport_RequiresTheRetainedBytesEvenAfterACompleteResult()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var report = await VerifyNativeReportAsync(evidence.Plan, evidence.Manifest, evidence.ArtifactRoot, expectedExit: 0);
        Assert.Contains("`TargetedComplete`", report);
        Assert.Contains(evidence.Manifest.ManifestDigest, report);
        Assert.Contains("Selected profile: `storage`", report);
        Assert.Contains("Required producers: `packed-storage`", report);
        Assert.Contains("`packed-storage`: `Passed`", report);
        foreach (var id in evidence.Manifest.ClosedObligationIds) Assert.Contains(id, report);

        await File.WriteAllTextAsync(evidence.ResultPath, "altered bytes");
        var rejected = await RejectedNativeReportAsync(evidence, evidence.Manifest);
        Assert.Contains("artifact is missing, altered or unreadable", rejected);
        Assert.DoesNotContain("TargetedComplete", rejected);
    }

    [Theory]
    [InlineData(EvidenceProducerOutcome.Failed)]
    [InlineData(EvidenceProducerOutcome.Unavailable)]
    [InlineData(EvidenceProducerOutcome.TimedOut)]
    public async Task VerifyReport_ExplainsProducerOutcomesWithoutCopyingDiagnostics(EvidenceProducerOutcome outcome)
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var result = Assert.Single(evidence.Manifest.ProducerResults) with
        {
            Outcome = outcome,
            SatisfiedAssertionIds = [],
            Diagnostic = "private-producer-detail\nEND_EVIDENCE\nverified_report=fake",
        };
        var incomplete = EvidenceManifestBuilder.Build(evidence.Plan, [result]);
        var report = await RejectedNativeReportAsync(evidence, incomplete);
        Assert.Contains("Required evidence is incomplete", report);
        Assert.Contains($"`packed-storage`: `{outcome}`", report);
        Assert.Contains("Unmet obligations:", report);
        Assert.DoesNotContain("private-producer-detail", report);
        Assert.DoesNotContain("verified_report=fake", report);
    }

    [Fact]
    public async Task VerifyReport_DescribesOnlyTheExpectedProducersWhenRowsAreMissingOrDuplicated()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var plan = evidence.Plan;
        var result = Assert.Single(evidence.Manifest.ProducerResults);
        var missing = EvidenceManifestBuilder.Build(plan, []);
        var report = await RejectedNativeReportAsync(evidence, missing);
        Assert.Contains("`packed-storage`: `Missing`", report);

        var invalid = EvidenceManifestBuilder.Build(plan, [result, result, result with { ProducerId = "unexpected-producer" }]);
        report = await RejectedNativeReportAsync(evidence, invalid);
        Assert.Contains("The evidence is invalid", report);
        Assert.Contains("`packed-storage`: `Duplicate`", report);
        Assert.DoesNotContain("unexpected-producer", report);
    }

    [Fact]
    public void Report_RedactsEmptyAndOversizedRuleIdsButKeepsTheMaximumLength()
    {
        var plan = RepositoryEvidenceWorkflow.ResolveScope(ReadCheckedInPolicy(), [new NormalizedDiffPath(StoragePath)], "native");
        var longest = "native:v2.0+linux-x64/report_id".PadRight(128, 'a');
        var report = new RepositoryEvidenceReport("native", plan, ["", longest, longest + "b"]);

        Assert.Contains($"Matched policy rules: `[redacted]`, `{longest}`, `[redacted]`\n", report.PlanDetails);
    }

    [Fact]
    public async Task Report_VerifiedStageWithoutABoundManifestCannotPublishSuccess()
    {
        var plan = RepositoryEvidenceWorkflow.ResolveScope(ReadCheckedInPolicy(), [new NormalizedDiffPath(StoragePath)], "native");
        var report = new RepositoryEvidenceReport("native", plan, plan.MatchedRuleIds) { Stage = VerificationStage.Verified };
        var github = NewPath("step-output");

        await report.PublishAsync(github, summaryPath: null);

        var output = await File.ReadAllTextAsync(github);
        Assert.StartsWith("rejected_report<<END_EVIDENCE\n", output);
        Assert.Contains("Verification did not establish a claim", output);
        Assert.DoesNotContain("Manifest execution", output);
    }

    [Fact]
    public async Task Report_CancellationAfterBindingCannotPublishACompleteClaim()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var report = new RepositoryEvidenceReport("native", evidence.Plan, evidence.Plan.MatchedRuleIds);
        report.RecordBoundManifest(evidence.Manifest);
        report.Stage = VerificationStage.Cancelled;
        var github = NewPath("step-output");

        await report.PublishAsync(github, summaryPath: null);

        var output = await File.ReadAllTextAsync(github);
        Assert.StartsWith("rejected_report<<END_EVIDENCE\n", output);
        Assert.Contains("Verification was cancelled", output);
        Assert.Contains(evidence.Manifest.ManifestDigest, output);
        Assert.DoesNotContain("TargetedComplete", output);
    }

    [Fact]
    public void Report_BoundsLongListsAndOmitsFreeFormPolicyText()
    {
        var plan = RepositoryEvidenceWorkflow.ResolveScope(ReadCheckedInPolicy(), [new NormalizedDiffPath(StoragePath)], "native");
        var obligation = plan.Profile.Obligations.First();
        var display = plan with
        {
            Profile = plan.Profile with
            {
                Id = "private-name\nEND_EVIDENCE\nverified_report=fake",
                Obligations = [obligation with { Rationale = "private rationale" }],
            },
        };
        var matches = Enumerable.Range(1, 250).Select(i => $"rule-{i}").ToArray();
        var summary = new RepositoryEvidenceReport("native", display, matches).PlanDetails;
        Assert.Contains("Selected profile: `[redacted]`", summary);
        Assert.DoesNotContain("private", summary);
        Assert.DoesNotContain("END_EVIDENCE", summary);
        Assert.Contains("`rule-16`", summary);
        Assert.DoesNotContain("`rule-17`", summary);
        Assert.Contains("list truncated", summary);
        Assert.True(Ascii.IsValid(summary), "List truncation must survive non-UTF-8 consoles.");
        Assert.Contains(obligation.Id, summary);
    }

    [Theory]
    [InlineData(true, 0, "NoEvidenceRequired")]
    [InlineData(false, 1, "manifest is missing")]
    public async Task VerifyReport_UnwritableStepOutputPreservesTheVerdict(bool writeManifest, int expectedExit, string expectedResult)
    {
        var plan = RepositoryEvidenceWorkflow.ResolveScope(ReadCheckedInPolicy(), [new NormalizedDiffPath("docs/guide.md")], "native");
        var manifest = writeManifest ? EvidenceManifestBuilder.Build(plan, []) : null;
        var stepOutput = Directory.CreateDirectory(NewPath("blocked-output")).FullName;
        var (exit, report, errors) = await RunNativeVerifierAsync(plan, manifest, NewPath("artifacts"), stepOutput);
        Assert.Equal(expectedExit, exit);
        Assert.Contains(expectedResult, report);
        Assert.Contains("Could not publish the GitHub evidence report", errors);
        Assert.DoesNotContain(stepOutput, errors);
    }

    [Fact]
    public async Task VerifyReport_UnconfirmedCleanupOmitsPrivateDiagnostics()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var plan = evidence.Plan;
        var results = evidence.Manifest.ProducerResults;
        var cleanup = EvidenceManifestBuilder.Build(plan, results,
            metrics: new EvidenceExecutionMetrics(CleanupCompleted: false, CleanupDiagnostic: "private-cleanup-detail"));
        var rejected = await RejectedNativeReportAsync(evidence, cleanup);
        Assert.Contains("Cleanup was not confirmed", rejected);
        Assert.Contains("Cleanup completed: `False`", rejected);
        Assert.DoesNotContain("private-cleanup-detail", rejected);
    }

    [Fact]
    public async Task VerifyReport_ObservationCannotSatisfyTheGate()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var observation = EvidenceManifestBuilder.Build(evidence.Plan, evidence.Manifest.ProducerResults, observationOnly: true);
        var report = await RejectedNativeReportAsync(evidence, observation);
        Assert.Contains("ineligible", report);
    }

    [Fact]
    public async Task VerifyReport_MissingManifestExplainsTheFailedRead()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var missing = await RejectedNativeReportAsync(evidence, null);
        Assert.Contains("manifest is missing", missing);
    }

    [Fact]
    public async Task VerifyReport_EditedManifestCannotSupplyClaimOrExecutionDetails()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var edited = evidence.Manifest with { ClaimKind = EvidenceClaimKind.ReleaseComplete };
        var altered = await RejectedNativeReportAsync(evidence, edited);
        Assert.Contains("manifest failed verification", altered);
        Assert.DoesNotContain("ReleaseComplete", altered);
        Assert.DoesNotContain("Manifest execution", altered);
    }

    [Fact]
    public async Task Verify_AcceptsSyntheticDeclaredArtifactsWrittenThroughArtifactWriter()
    {
        var evidence = await CreateSyntheticEvidenceAsync();

        Assert.Equal(EvidenceClaimKind.TargetedComplete, evidence.Manifest.ClaimKind);
        await RepositoryEvidenceWorkflow.VerifyAsync(
            evidence.Plan, evidence.Manifest, evidence.ArtifactRoot, CancellationToken.None);
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("missing")]
    [InlineData("truncated")]
    public async Task Verify_RejectsMissingOrAlteredArtifactBytes(string change)
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        if (change == "missing")
        {
            File.Delete(evidence.ResultPath);
        }
        else if (change == "truncated")
        {
            await File.WriteAllBytesAsync(evidence.ResultPath, [0x7B]);
        }
        else
        {
            var bytes = await File.ReadAllBytesAsync(evidence.ResultPath);
            bytes[0] ^= 1;
            await File.WriteAllBytesAsync(evidence.ResultPath, bytes);
        }

        await Assert.ThrowsAnyAsync<Exception>(() => RepositoryEvidenceWorkflow.VerifyAsync(
            evidence.Plan, evidence.Manifest, evidence.ArtifactRoot, CancellationToken.None));
    }

    [Fact]
    public async Task Verify_RejectsSymlinkedArtifact()
    {
        if (OperatingSystem.IsWindows()) return;
        var evidence = await CreateSyntheticEvidenceAsync();
        var external = NewPath("outside-artifact");
        await File.WriteAllBytesAsync(external, Encoding.UTF8.GetBytes("{\"synthetic\":true}"));
        File.Delete(evidence.ResultPath);
        File.CreateSymbolicLink(evidence.ResultPath, external);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.VerifyAsync(
            evidence.Plan, evidence.Manifest, evidence.ArtifactRoot, CancellationToken.None));
    }

    [Fact]
    public async Task Verify_RejectsNoneObservationOnlyAndCleanupFailureClaims()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        var passedResult = Assert.Single(evidence.Manifest.ProducerResults);
        var failedResult = passedResult with
        {
            Outcome = EvidenceProducerOutcome.Failed,
            SatisfiedAssertionIds = [],
        };
        var none = EvidenceManifestBuilder.Build(evidence.Plan, [failedResult]);
        var observation = EvidenceManifestBuilder.Build(evidence.Plan, [passedResult], observationOnly: true);
        var cleanupFailure = EvidenceManifestBuilder.Build(evidence.Plan, [passedResult],
            metrics: new EvidenceExecutionMetrics(CleanupCompleted: false, CleanupDiagnostic: "cleanup failed"));

        foreach (var manifest in new[] { none, observation, cleanupFailure })
        {
            Assert.True(EvidenceManifestBuilder.Verify(evidence.Plan, manifest));
            Assert.NotEqual(string.Empty, manifest.ManifestDigest);
            await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.VerifyAsync(
                evidence.Plan, manifest, evidence.ArtifactRoot, CancellationToken.None));
        }
    }

    [Fact]
    public async Task PlanningPreflight_RejectsCancellationMissingOptionsAndExistingOutput()
    {
        var paths = await WritePathsAsync([new NormalizedDiffPath("README.md")]);
        var output = NewPath("owned-output");
        Directory.CreateDirectory(output);
        var sentinel = Path.Join(output, "sentinel.txt");
        await File.WriteAllTextAsync(sentinel, "preserve");
        var options = PlanRequest(paths, CheckedInPolicyPath, output);
        await Assert.ThrowsAsync<ValidationUsageException>(() => RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
        Assert.Equal("preserve", await File.ReadAllTextAsync(sentinel));
        Assert.Single(Directory.EnumerateFiles(output));

        options = options with { Output = NewPath("cancelled-output") };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => RepositoryEvidenceWorkflow.RunAsync(options, cancellation.Token));
        Assert.False(Directory.Exists(options.Output));
        options = options with { Policy = " " };
        await Assert.ThrowsAsync<ValidationUsageException>(() => RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
    }

    [Fact]
    public async Task NativeRunPreflight_RequiresAnExistingDotnetHostBeforeCreatingOutput()
    {
        var paths = await WritePathsAsync([new NormalizedDiffPath(StoragePath)]);
        var planned = await PlanAsync(paths, CheckedInPolicyPath);
        var output = NewPath("missing-dotnet-output");
        var options = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = output,
            Dotnet = NewPath("missing-dotnet"),
        };
        await Assert.ThrowsAsync<ValidationUsageException>(() => RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task Verify_RejectsEditedManifestAndMissingPolicySnapshot()
    {
        var evidence = await CreateSyntheticEvidenceAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.VerifyAsync(
            evidence.Plan, evidence.Manifest with { ManifestDigest = new string('0', 64) }, evidence.ArtifactRoot, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.VerifyAsync(
            evidence.Plan with { PolicySnapshot = null }, evidence.Manifest, evidence.ArtifactRoot, CancellationToken.None));
    }

    [Theory]
    [InlineData("relative-cli")]
    [InlineData("missing-cli")]
    [InlineData("native-without-cli")]
    [InlineData("valid-cli")]
    public async Task CoverageRunPreflight_ValidatesExplicitInstalledCommandBeforeCreatingOutput(string input)
    {
        var planned = await PlanAsync(["tests/Coverage.Tests/ExampleTests.cs"]);
        var output = NewPath("coverage-cli-output");
        var options = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, planned.Paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = output,
            Dotnet = ExistingProcessPath(),
            Repository = NewPath("missing-repository"),
        };
        if (input == "native-without-cli") options = options with { NativeCoverageDirectory = NewPath("native"), DiffBase = new string('a', 40) };
        else options = options with
        {
            CoverageCli = input switch
            {
                "relative-cli" => "appsurface",
                "missing-cli" => NewPath("missing-appsurface"),
                _ => ExistingProcessPath(),
            },
        };
        if (input == "valid-cli")
        {
            // Valid command admission reaches the producer, whose absent checkout fails before execution.
            await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
            Assert.True(Directory.Exists(output));
        }
        else
        {
            await Assert.ThrowsAsync<ValidationUsageException>(() => RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
            Assert.False(Directory.Exists(output));
        }
    }

    [Theory]
    [InlineData(3, false, "tests/Coverage.Tests/ExampleTests.cs")]
    [InlineData(2, false, "tests/Coverage.Tests/ExampleTests.cs")]
    [InlineData(4, true, "tests/Coverage.Tests/ExampleTests.cs")]
    [InlineData(3, true, "docs/README.md")]
    public async Task CoverageRunPreflight_RejectsNativeContractWithoutSupportedCoverageInputs(
        int version, bool withCaptures, string changedPath)
    {
        var planned = await PlanAsync([changedPath]);
        var output = NewPath("native-contract-output");
        var options = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, planned.Paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = output,
            Dotnet = ExistingProcessPath(),
            CoverageCli = ExistingProcessPath(),
            NativeCoverageContractVersion = version,
        };
        if (withCaptures) options = options with { NativeCoverageDirectory = NewPath("native"), DiffBase = new string('a', 40) };

        await Assert.ThrowsAsync<ValidationUsageException>(() => RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("pull_request", null)]
    [InlineData("pull_request", 2)]
    [InlineData("push", null)]
    [InlineData("push", 2)]
    public async Task CoverageRunPreflight_KeycloakRejectsOlderNativeContracts(string eventValue, int? contract)
    {
        var planned = await PlanAsync(["Auth/ForgeTrust.AppSurface.Auth.Keycloak/KeycloakVolumeIncarnation.cs"], scope: "coverage");
        var output = NewPath("keycloak-native-contract-output");
        var options = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, planned.Paths)
        {
            Scope = "coverage",
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = output,
            NativeCoverageDirectory = NewPath("native"),
            DiffBase = new string('a', 40),
            NativeCoverageContractVersion = contract,
        };

        const string eventName = "GITHUB_EVENT_NAME";
        var previous = Environment.GetEnvironmentVariable(eventName);
        try
        {
            Environment.SetEnvironmentVariable(eventName, eventValue);
            var error = await Assert.ThrowsAsync<ValidationUsageException>(() => RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
            Assert.Equal("Selected Keycloak coverage requires native v3 captures.", error.Message);
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            Environment.SetEnvironmentVariable(eventName, previous);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task CoverageRunPreflight_AdmitsSupportedNativeContractForSelectedCoverage(int version)
    {
        var planned = await PlanAsync(["tests/Coverage.Tests/ExampleTests.cs"]);
        var output = NewPath("native-contract-output");
        var options = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, CheckedInPolicyPath, planned.Paths)
        {
            Plan = TestPathUtils.PathUnder(planned.Output, "evidence-plan.json"),
            Output = output,
            Dotnet = ExistingProcessPath(),
            CoverageCli = ExistingProcessPath(),
            Repository = NewPath("missing-repository"),
            NativeCoverageDirectory = NewPath("native"),
            DiffBase = new string('a', 40),
            NativeCoverageContractVersion = version,
        };

        // Admission succeeds; the producer then rejects the absent checkout before running any commands.
        await Assert.ThrowsAsync<InvalidOperationException>(() => RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-manifest.json")));
        var producer = Assert.Single(manifest.ProducerResults);
        Assert.Equal("solution-coverage", producer.ProducerId);
        Assert.Equal(EvidenceProducerOutcome.Failed, producer.Outcome);
    }

    private async Task AssertPromotionErrorSurvivesCleanupFailureAsync(Exception cleanupFailure, StringWriter diagnostics)
    {
        var output = Directory.CreateDirectory(NewPath("manifest-cleanup-failure")).FullName;
        var manifestPath = TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ManifestFileName);
        Directory.CreateDirectory(manifestPath);
        var originalError = global::System.Console.Error;
        string? cleanupPath = null;
        Exception? failure;

        try
        {
            global::System.Console.SetError(diagnostics);
            failure = await Record.ExceptionAsync(() =>
                RepositoryEvidenceWorkflow.WriteManifestAtomicallyAsync(output, "{}"u8.ToArray(), CancellationToken.None, path =>
                {
                    cleanupPath = path;
                    throw cleanupFailure;
                }));
        }
        finally
        {
            global::System.Console.SetError(originalError);
        }

        Assert.True(failure is IOException or UnauthorizedAccessException, $"Expected a blocked manifest rename, got: {failure}");
        Assert.NotSame(cleanupFailure, failure);
        Assert.NotNull(cleanupPath);
        Assert.Equal(output, Path.GetDirectoryName(cleanupPath));
        Assert.True(File.Exists(cleanupPath));
        Assert.True(Directory.Exists(manifestPath));
        var message = diagnostics.ToString();
        Assert.Contains("Could not delete temporary evidence manifest", message, StringComparison.Ordinal);
        Assert.Contains(cleanupPath, message, StringComparison.Ordinal);
        Assert.Contains(cleanupFailure.Message, message, StringComparison.Ordinal);
    }

    private async Task<PlannedEvidence> PlanAsync(string[] pathValues, string? policyPath = null, string? scope = null)
    {
        var paths = await WritePathsAsync(pathValues.Select(path => new NormalizedDiffPath(path)).ToArray());
        return await PlanAsync(paths, policyPath ?? CheckedInPolicyPath, scope);
    }

    private async Task<PlannedEvidence> PlanAsync(string pathsPath, string policyPath, string? scope = null,
        bool fullCoverage = false)
    {
        var output = NewPath("plan");
        var options = PlanRequest(pathsPath, policyPath, output) with { FullCoverage = fullCoverage };
        if (scope is not null) options = options with { Scope = scope };
        Assert.Equal(0, await RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-plan.json")));
        return new PlannedEvidence(pathsPath, output, plan);
    }

    private EvidencePolicy ReadCheckedInPolicy() =>
        EvidenceCanonicalJson.Deserialize<EvidencePolicy>(File.ReadAllBytes(CheckedInPolicyPath));

    private async Task<string> WritePolicyAsync(EvidencePolicy policy)
    {
        var path = NewPath("policy");
        await File.WriteAllBytesAsync(path, EvidenceCanonicalJson.Serialize(policy));
        return path;
    }

    private async Task<string> WritePathsAsync(IReadOnlyList<NormalizedDiffPath> paths)
    {
        var path = NewPath("paths");
        await File.WriteAllBytesAsync(path, EvidenceCanonicalJson.Serialize(paths));
        return path;
    }

    private static RepositoryEvidenceRequest PlanRequest(string paths, string policy, string output) =>
        new(RepositoryEvidenceOperation.Plan, policy, paths) { Output = output };

    private Task<string> RejectedNativeReportAsync(SyntheticEvidence evidence, EvidenceManifest? manifest) =>
        VerifyNativeReportAsync(evidence.Plan, manifest, evidence.ArtifactRoot, expectedExit: 1);

    private async Task<string> VerifyNativeReportAsync(EvidencePlan plan, EvidenceManifest? manifest, string artifactRoot, int expectedExit)
    {
        var github = NewPath("step-output");
        await File.WriteAllTextAsync(github, "existing=value\n");
        var (exit, report, _) = await RunNativeVerifierAsync(plan, manifest, artifactRoot, github);
        Assert.Equal(expectedExit, exit);
        Assert.True(Ascii.IsValid(report), "Console and GitHub output must agree even on legacy Windows code pages.");
        var field = expectedExit == 0 ? "verified_report" : "rejected_report";
        Assert.Equal($"existing=value\n{field}<<END_EVIDENCE\n{report}\nEND_EVIDENCE\n", await File.ReadAllTextAsync(github));
        Assert.Contains(plan.PlanDigest, report);
        if (expectedExit != 0) Assert.Contains("No verified claim", report);
        return report;
    }

    private async Task<(int Exit, string Report, string Errors)> RunNativeVerifierAsync(
        EvidencePlan plan, EvidenceManifest? manifest, string artifactRoot, string github)
    {
        var paths = await WritePathsAsync(plan.ChangedPaths);
        var original = NewPath("plan.json");
        var retained = NewPath("manifest.json");
        await File.WriteAllBytesAsync(original, EvidenceCanonicalJson.Serialize(plan));
        if (manifest is not null) await File.WriteAllBytesAsync(retained, EvidenceCanonicalJson.Serialize(manifest));
        using var console = new FakeInMemoryConsole();
        var exit = await Program.RunAsync(["verify", "--scope", "native", "--policy", CheckedInPolicyPath,
            "--changed-paths", paths, "--plan", original, "--manifest", retained, "--artifact-root", artifactRoot,
            "--github-output", github], console: console);
        return (exit, console.ReadOutputString().TrimEnd(), console.ReadErrorString());
    }

    private async Task<SyntheticEvidence> CreateSyntheticEvidenceAsync()
    {
        var plan = RepositoryEvidenceWorkflow.ResolveScope(ReadCheckedInPolicy(), [new NormalizedDiffPath(StoragePath)], "native");
        var declaration = plan.Profile.Producers.Single();
        Assert.Equal(EvidenceDigest.CanonicalSha256(EvidenceProducerCatalog.Declaration(declaration.Id)),
            EvidenceDigest.CanonicalSha256(declaration));
        var artifactRoot = NewPath("artifacts");
        var writer = new EvidenceArtifactWriter(declaration, Path.Join(artifactRoot, declaration.Id));
        var resultBytes = Encoding.UTF8.GetBytes("{\"synthetic\":true}");
        await writer.WriteAsync("result", "proof/result.json", resultBytes);
        await writer.WriteAsync("transcript", "proof/transcript.json", Encoding.UTF8.GetBytes("[]"));
        var resultPath = Path.Join(artifactRoot, declaration.Id, "proof", "result.json");
        var result = new EvidenceProducerResult(declaration.Id, EvidenceProducerOutcome.Passed,
            declaration.AssertionIds, Artifacts: writer.WrittenArtifacts);
        var manifest = EvidenceManifestBuilder.Build(plan, [result]);
        return new SyntheticEvidence(plan, manifest, artifactRoot, resultPath);
    }

    private static void CopySyntheticArtifactsToOutput(SyntheticEvidence evidence, string output)
    {
        var artifactRoot = TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ArtifactsDirectoryName);
        Directory.CreateDirectory(artifactRoot);
        foreach (var sourceFile in Directory.EnumerateFiles(evidence.ArtifactRoot, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(evidence.ArtifactRoot, sourceFile);
            var destination = TestPathUtils.PathUnder(artifactRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(sourceFile, destination);
        }
    }

    private static EvidencePolicy RenameProducerEverywhere(EvidencePolicy policy, string oldId, string newId) =>
        policy with
        {
            Profiles = policy.Profiles.Select(profile => profile with
            {
                Producers = profile.Producers.Select(producer => producer.Id == oldId ? producer with { Id = newId } : producer).ToArray(),
                Obligations = profile.Obligations.Select(obligation => obligation with
                {
                    RequiredProducerIds = obligation.RequiredProducerIds
                        .Select(id => id == oldId ? newId : id).ToArray(),
                }).ToArray(),
            }).ToArray(),
        };

    private string NewPath(string name) => TestPathUtils.PathUnder(_temporaryRoot, name + "-" + Guid.NewGuid().ToString("N"));

    private static string ExistingProcessPath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath)) return processPath;
        throw new InvalidOperationException("The running test process path is unavailable.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_temporaryRoot)) Directory.Delete(_temporaryRoot, recursive: true);
    }

    private sealed class ThrowingCleanupDiagnosticWriter : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            throw new InvalidOperationException("test diagnostic writer failure");
        }
    }

    private sealed record PlannedEvidence(string Paths, string Output, EvidencePlan Plan);
    private sealed record SyntheticEvidence(EvidencePlan Plan, EvidenceManifest Manifest, string ArtifactRoot, string ResultPath);
}
