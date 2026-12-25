using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>
/// Pins how the checked-in policy routes pull requests to scoped patch coverage. <see cref="ScopedCoverageRoutesTests"/>
/// proves that the routes are exactly the generated ones and that generation selects every test project that contains,
/// links or references a routed directory. Neither can detect a test that only opens or runs a routed file by path; an
/// area must name that test in its <c>extraTests</c>.
/// </summary>
[Collection("Native evidence program")]
public sealed class RepositoryScopedCoverageRoutingTests : IDisposable
{
    private const string PolicyPath = ".github/evidence.policy.json";
    private readonly string _repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
    private readonly string _temporaryRoot = Directory.CreateTempSubdirectory("scoped-coverage-routing-").FullName;

    public void Dispose() => Directory.Delete(_temporaryRoot, recursive: true);

    public static TheoryData<string[], string?, string[], bool> RoutingCases => new()
    {
        // A leaf package change runs only its affected tests plus package checks, and never the native matrix.
        { ["Web/ForgeTrust.AppSurface.Web.Push/AppSurfaceWebPushSender.cs"], null, ["package-checks", "scoped-web-push"], false },
        { ["Web/ForgeTrust.AppSurface.Web.Push/AppSurfaceWebPushSender.cs"], "coverage", ["scoped-web-push"], false },
        { ["Durable/ForgeTrust.AppSurface.Durable.Testing/DurableHostScenario.cs"], null,
            ["package-checks", "scoped-durable-testing"], false },
        { ["PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing/PostgreSqlFixture.cs"], null,
            ["package-checks", "scoped-postgresql-testing"], false },
        { ["Durable/ForgeTrust.AppSurface.Durable.Testing/DurableHostScenario.cs",
            "PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing/PostgreSqlFixture.cs"], null,
            ["package-checks", "scoped-durable-testing", "scoped-postgresql-testing"], false },
        { ["Durable/ForgeTrust.AppSurface.Durable.Testing/DurableHostScenario.cs",
            "PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing/packages.lock.json"], "coverage", ["solution-coverage"], true },
        // Source plus its tests selects both scoped routes; both stay cheap.
        { ["Web/ForgeTrust.AppSurface.Web.Push/AppSurfaceWebPushSender.cs", "Web/ForgeTrust.AppSurface.Web.Push.Tests/X.cs"], "coverage",
            ["scoped-tests-web-push-tests", "scoped-web-push"], false },
        // A project file can change what other assemblies receive, so it keeps the repository-wide gate.
        { ["Web/ForgeTrust.AppSurface.Web.Push/ForgeTrust.AppSurface.Web.Push.csproj"], "coverage", ["solution-coverage"], true },
        // Repository-wide tests read every project and lock file, so neither takes a scoped route.
        { ["Web/ForgeTrust.AppSurface.Web.Push/packages.lock.json"], "coverage", ["solution-coverage"], true },
        { ["Cli/ForgeTrust.AppSurface.Cli.Tests/ForgeTrust.AppSurface.Cli.Tests.csproj"], "coverage", ["solution-coverage"], false },
        { ["Cli/ForgeTrust.AppSurface.Cli.Tests/packages.lock.json"], "coverage", ["solution-coverage"], false },
        // The path-policy tests in another project read these fixtures by path.
        { ["Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi/ApiFixtures.cs"], "coverage", ["solution-coverage"], false },
        { ["Web/ForgeTrust.RazorWire.IntegrationTests/TestData/Issue164CSharpApi/ApiFixtures.cs"], "coverage", ["solution-coverage"], false },
        // Slow suites in three other projects read this example's files by path, so it has no area route.
        { ["examples/durable-postgresql/Program.cs"], "coverage", ["solution-coverage"], true },
        // Package documentation stays a package-only check.
        { ["Web/ForgeTrust.AppSurface.Web.Push/README.md"], null, ["package-checks"], false },
        // A test-only change runs only the changed test project.
        { ["Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageRunTests.cs"], "coverage", ["scoped-tests-cli-tests"], false },
        { ["ForgeTrust.AppSurface.Core.Tests/X.cs"], "coverage", ["scoped-tests-core-tests"], false },
        // A test project another test project compiles against brings its dependent along.
        { ["examples/durable-external-activation.tests/X.cs"], "coverage", ["scoped-tests-durableexternalactivationexample-tests"], false },
        // A heavily shared source keeps the repository-wide gate, and redundant scoped routes are dropped.
        { ["ForgeTrust.AppSurface.Core/X.cs", "Cli/ForgeTrust.AppSurface.Cli.Tests/X.cs"], "coverage", ["solution-coverage"], true },
        { ["ForgeTrust.AppSurface.Core/X.cs", "Cli/ForgeTrust.AppSurface.Cli.Tests/X.cs"], null, ["package-checks", "solution-coverage"], true },
        { ["Web/ForgeTrust.AppSurface.Web.Push/X.cs", "ForgeTrust.AppSurface.Core/X.cs"], "coverage", ["solution-coverage"], true },
    };

    [Theory]
    [MemberData(nameof(RoutingCases))]
    public async Task CheckedInPolicy_RoutesChangesToTheNarrowestSafeCoverage(string[] paths, string? scope, string[] expectedProducers,
        bool expectedNative)
    {
        var (plan, selection) = await PlanAsync(paths, scope);

        Assert.Equal(expectedProducers.Order(StringComparer.Ordinal), plan.Profile.Producers.Select(producer => producer.Id).Order(StringComparer.Ordinal));
        Assert.Equal(expectedNative, selection.GetProperty("requiresNativeCoverage").GetBoolean());
        Assert.Equal(expectedProducers.Contains("solution-coverage"), selection.GetProperty("requiresSolutionCoverage").GetBoolean());
        Assert.Equal(expectedProducers.Any(id => id.StartsWith("scoped-", StringComparison.Ordinal)),
            selection.GetProperty("requiresScopedCoverage").GetBoolean());
        Assert.Equal(expectedProducers.Any(id => id == "solution-coverage" || id.StartsWith("scoped-", StringComparison.Ordinal)),
            selection.GetProperty("requiresCoverage").GetBoolean());
        Assert.Equal(plan.PlanDigest, new EvidencePlanner().Resolve(plan.PolicySnapshot!, plan.ChangedPaths).PlanDigest);
    }

    [Theory]
    [InlineData("Aspire/ForgeTrust.AppSurface.Aspire.Tests/X.cs", true)]
    [InlineData("tools/ForgeTrust.AppSurface.PackageIndex.Tests/X.cs", true)]
    [InlineData("Cli/ForgeTrust.AppSurface.Cli.Tests/X.cs", false)]
    [InlineData("ForgeTrust.AppSurface.Core/X.cs", false)]
    public async Task TransportCheck_IsOwnedByScopedCoverageOnlyWhenPackageIndexIsIncluded(string path, bool expected)
    {
        var (_, selection) = await PlanAsync([path], "coverage");
        Assert.Equal(expected, selection.GetProperty("scopedCoverageIncludesTransport").GetBoolean());
    }

    [Theory]
    [InlineData("examples/console-app/Program.cs", "scoped-example-console", new string[]
    {
        "Config/ForgeTrust.AppSurface.Config.Tests/ForgeTrust.AppSurface.Config.Tests.csproj",
        "Console/ForgeTrust.AppSurface.Console.Tests/ForgeTrust.AppSurface.Console.Tests.csproj",
    })]
    [InlineData("Config/ForgeTrust.AppSurface.Config.Testing/ConfigProviderContract.cs", "scoped-config-testing", new string[]
    {
        "Config/ForgeTrust.AppSurface.Config.GoogleSecretManager.Tests/ForgeTrust.AppSurface.Config.GoogleSecretManager.Tests.csproj",
        "Config/ForgeTrust.AppSurface.Config.LocalSecrets.Tests/ForgeTrust.AppSurface.Config.LocalSecrets.Tests.csproj",
        "Config/ForgeTrust.AppSurface.Config.Testing.Tests/ForgeTrust.AppSurface.Config.Testing.Tests.csproj",
        "Config/ForgeTrust.AppSurface.Config.Tests/ForgeTrust.AppSurface.Config.Tests.csproj",
    })]
    public async Task ConfigRoutes_UseTwoParallelSlotsWithoutExclusiveProjects(string path, string route, string[] expectedProjects)
    {
        var (plan, _) = await PlanAsync([path], "coverage");
        var producer = Assert.Single(plan.Profile.Producers);

        Assert.Equal(route, producer.Id);
        Assert.Equal(expectedProjects.Order(StringComparer.Ordinal), producer.CoverageScope!.Projects.Order(StringComparer.Ordinal));

        var nestedPolicy = ScopedCoverageProducer.NestedPolicy(producer, _repository);
        var nestedProducer = Assert.Single(Assert.Single(nestedPolicy.Profiles).Producers);
        // A mixed schedule can also have two slots. Require the plain schedule with no exclusive projects.
        Assert.Equal(new EvidenceCoverageExecutionOptions(Configuration: "Release", Parallelism: 2), nestedProducer.CoverageExecution);
    }

    [Theory]
    [InlineData("Web/ForgeTrust.AppSurface.Web.Push/AppSurfaceWebPushSender.cs")]
    [InlineData("Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageRunTests.cs")]
    [InlineData("Web/ForgeTrust.AppSurface.Web.Push/README.md")]
    public async Task FullCoverage_ForcesTheRepositoryWideGateWhateverTheChangeSelects(string path)
    {
        var (scoped, _) = await PlanAsync([path], "coverage");
        var (full, selection) = await PlanAsync([path], "coverage", fullCoverage: true);

        Assert.DoesNotContain(scoped.Profile.Producers, producer => producer.Id == "solution-coverage");
        Assert.Equal(["solution-coverage"], full.Profile.Producers.Select(producer => producer.Id));
        Assert.True(selection.GetProperty("requiresSolutionCoverage").GetBoolean());
        Assert.False(selection.GetProperty("requiresScopedCoverage").GetBoolean());
        Assert.False(selection.GetProperty("requiresNativeCoverage").GetBoolean());
        Assert.NotEqual(scoped.PolicyId, full.PolicyId);
    }

    [Theory]
    [InlineData("ForgeTrust.AppSurface.Core/X.cs", true)]
    [InlineData("Web/ForgeTrust.AppSurface.Web.Push/X.cs", false)]
    public async Task FullCoverage_KeepsTheNativeMatrixTheChangeSelects(string path, bool expected)
    {
        foreach (var fullCoverage in new[] { true, false })
        {
            var (_, selection) = await PlanAsync([path], "coverage", fullCoverage);
            Assert.Equal(expected, selection.GetProperty("requiresNativeCoverage").GetBoolean());
        }
    }

    [Theory]
    [InlineData("Web/ForgeTrust.RazorWire.IntegrationTests/X.cs", "ForgeTrust.AppSurface.Cli")]
    [InlineData("Flow/ForgeTrust.AppSurface.Flow.Tests/X.cs", "ForgeTrust.AppSurface.Flow.Generators")]
    [InlineData("Durable/ForgeTrust.AppSurface.Durable.PostgreSql.Tests/X.cs", "ForgeTrust.AppSurface.Durable.PostgreSql.TestHost")]
    public async Task TestOnlyRoute_DoesNotDeclareAnAssemblyItsReportCannotName(string path, string hidden)
    {
        var (plan, _) = await PlanAsync([path], "coverage");

        Assert.NotEqual(hidden, Assert.Single(Assert.Single(plan.Profile.Producers).CoverageScope!.Sources).Assembly);
    }

    [Fact]
    public async Task FullCoverage_FalseKeepsThePathSelectedRoute()
    {
        var (plan, _) = await PlanAsync(["Web/ForgeTrust.AppSurface.Web.Push/X.cs"], "coverage", fullCoverage: false);

        Assert.Equal(["scoped-web-push"], plan.Profile.Producers.Select(producer => producer.Id));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("packages")]
    [InlineData("native")]
    public async Task FullCoverage_RequiresTheCoverageLane(string scope) =>
        await Assert.ThrowsAsync<ValidationUsageException>(() => PlanAsync(["Web/ForgeTrust.AppSurface.Web.Push/X.cs"], scope, fullCoverage: true));

    [Fact]
    public void ResolveScope_RejectsFullCoverageOutsideTheCoverageLane()
    {
        var policy = ReadPolicy();

        Assert.Throws<ValidationUsageException>(() => RepositoryEvidenceWorkflow.ResolveScope(policy, [new("x.cs")], "packages", fullCoverage: true));
        Assert.Throws<ValidationUsageException>(() => RepositoryEvidenceWorkflow.ResolveScope(policy, [new("x.cs")], "unknown"));
    }

    [Fact]
    public async Task NativeLifecycle_UsesPromotedKeycloakCoverageForAPackageOnlyJourney()
    {
        // The checked-in storage profile already owns solution coverage. Remove that explicit
        // producer so only the scoped Keycloak change can trigger solution ownership.
        var policy = ReadPolicy();
        var edited = policy with
        {
            Profiles = policy.Profiles.Select(profile => profile.Id != "storage" ? profile : profile with
            {
                Producers = profile.Producers.Where(p => p.Id == "packed-storage").ToArray(),
                Obligations = profile.Obligations.Where(o => o.RequiredProducerIds.Contains("packed-storage")).ToArray(),
            }).ToArray(),
        };
        var policyPath = TestPathUtils.PathUnder(_temporaryRoot, "package-only.json");
        await File.WriteAllBytesAsync(policyPath, EvidenceCanonicalJson.Serialize(edited));
        const string storage = "tools/ForgeTrust.AppSurface.Evidence.Validation/PackedStorageProducer.cs";
        string[] paths = [storage, "Auth/ForgeTrust.AppSurface.Auth.Keycloak/KeycloakVolumeIncarnation.cs"];
        var (coverage, selection) = await PlanAsync(paths, "coverage", policyPath: policyPath);
        Assert.Equal("solution-coverage", Assert.Single(coverage.Profile.Producers).Id);
        Assert.True(selection.GetProperty("requiresKeycloakNativeCoverage").GetBoolean());

        var mode = OperatingSystem.IsLinux() ? "solution" : "remaining";
        var (native, _) = await PlanAsync(paths, "native", policyPath: policyPath, lifecycle: mode);
        string[] expected = OperatingSystem.IsLinux() ? ["packed-storage"] : ["packed-storage", RepositoryTestProducer.RemainingId];
        Assert.Equal(expected, native.Profile.Producers.Select(producer => producer.Id));
        await Assert.ThrowsAsync<ValidationUsageException>(() =>
            PlanAsync([storage], "native", policyPath: policyPath, lifecycle: mode));
    }

    [Fact]
    public async Task Plan_RejectsAScopedDeclarationThatWeakensTheFixedGate()
    {
        var policy = ReadPolicy();
        var profile = policy.Profiles.Single(candidate => candidate.Id == "scoped-web-push");
        var producer = profile.Producers.Single(candidate => candidate.Id == "scoped-web-push");
        var weakened = producer with { CoverageScope = producer.CoverageScope! with { MinPatchLinePercent = 50 } };
        var edited = policy with
        {
            Profiles = policy.Profiles.Select(candidate => candidate.Id == profile.Id
                ? candidate with { Producers = candidate.Producers.Select(item => item.Id == producer.Id ? weakened : item).ToArray() }
                : candidate).ToArray(),
        };
        var path = TestPathUtils.PathUnder(_temporaryRoot, "weakened-policy.json");
        await File.WriteAllBytesAsync(path, EvidenceCanonicalJson.Serialize(edited));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => PlanAsync(["docs/x.md"], null, policyPath: path));
        Assert.Contains("repository producer contract matches implementation", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpectedDeclaration_UsesTheScopedTemplateOnlyForScopedProducers()
    {
        var scoped = ScopedCoverageProducer.Declaration("scoped-x", new(["a/A.Tests/A.Tests.csproj"], [new("a/A/**", "A")]));

        Assert.Equal(EvidenceDigest.CanonicalSha256(scoped),
            EvidenceDigest.CanonicalSha256(EvidenceProducerCatalog.ExpectedDeclaration(scoped)));
        Assert.Equal(EvidenceProducerCatalog.Declaration("package-checks"),
            EvidenceProducerCatalog.ExpectedDeclaration(EvidenceProducerCatalog.Declaration("package-checks")), DeclarationComparer.Instance);
        Assert.Throws<ArgumentException>(() => EvidenceProducerCatalog.ExpectedDeclaration(scoped with { Id = "x", CoverageScope = null }));
    }

    private EvidencePolicy ReadPolicy() =>
        EvidenceCanonicalJson.Deserialize<EvidencePolicy>(File.ReadAllBytes(TestPathUtils.PathUnder(_repository, PolicyPath)));

    private async Task<(EvidencePlan Plan, JsonElement Selection)> PlanAsync(string[] paths, string? scope, bool fullCoverage = false,
        string? policyPath = null, string? lifecycle = null)
    {
        var name = Guid.NewGuid().ToString("N");
        var pathsFile = TestPathUtils.PathUnder(_temporaryRoot, name + "-paths.json");
        await File.WriteAllBytesAsync(pathsFile, EvidenceCanonicalJson.Serialize(paths.Select(path => new NormalizedDiffPath(path)).ToArray()));
        var output = TestPathUtils.PathUnder(_temporaryRoot, name + "-plan");
        var request = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Plan,
            policyPath ?? TestPathUtils.PathUnder(_repository, PolicyPath), pathsFile)
        {
            Scope = scope ?? "all",
            Lifecycle = lifecycle,
            FullCoverage = fullCoverage,
            Output = output,
        };
        Assert.Equal(0, await RepositoryEvidenceWorkflow.RunAsync(request, CancellationToken.None));
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-plan.json")));
        using var selection = JsonDocument.Parse(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "selection.json")));
        return (plan, selection.RootElement.Clone());
    }

    private sealed class DeclarationComparer : IEqualityComparer<EvidenceProducerDeclaration>
    {
        public static readonly DeclarationComparer Instance = new();

        public bool Equals(EvidenceProducerDeclaration? x, EvidenceProducerDeclaration? y) =>
            EvidenceDigest.CanonicalSha256(x!) == EvidenceDigest.CanonicalSha256(y!);

        public int GetHashCode(EvidenceProducerDeclaration obj) => EvidenceDigest.CanonicalSha256(obj).GetHashCode(StringComparison.Ordinal);
    }
}
