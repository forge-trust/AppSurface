using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>
/// Pins how the checked-in policy routes pull requests to scoped patch coverage, and guards every scoped route
/// against the real project graph so a route can never skip a test project that compiles or references its sources.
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
        // Source plus its tests selects both scoped routes; both stay cheap.
        { ["Web/ForgeTrust.AppSurface.Web.Push/AppSurfaceWebPushSender.cs", "Web/ForgeTrust.AppSurface.Web.Push.Tests/X.cs"], "coverage",
            ["scoped-tests-web-push-tests", "scoped-web-push"], false },
        // A project file can change what other assemblies receive, so it keeps the repository-wide gate.
        { ["Web/ForgeTrust.AppSurface.Web.Push/ForgeTrust.AppSurface.Web.Push.csproj"], "coverage", ["solution-coverage"], true },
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
    [InlineData("Web/ForgeTrust.AppSurface.Web.Push/AppSurfaceWebPushSender.cs")]
    [InlineData("Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageRunTests.cs")]
    [InlineData("Web/ForgeTrust.AppSurface.Web.Push/README.md")]
    public async Task FullCoverage_ForcesTheRepositoryWideGateWhateverTheChangeSelects(string path)
    {
        var (scoped, _) = await PlanAsync([path], "coverage");
        var (full, selection) = await PlanAsync([path], "coverage", fullCoverage: "true");

        Assert.DoesNotContain(scoped.Profile.Producers, producer => producer.Id == "solution-coverage");
        Assert.Equal(["solution-coverage"], full.Profile.Producers.Select(producer => producer.Id));
        Assert.True(selection.GetProperty("requiresSolutionCoverage").GetBoolean());
        Assert.False(selection.GetProperty("requiresScopedCoverage").GetBoolean());
        Assert.False(selection.GetProperty("requiresNativeCoverage").GetBoolean());
        Assert.NotEqual(scoped.PolicyId, full.PolicyId);
    }

    [Fact]
    public async Task FullCoverage_FalseKeepsThePathSelectedRoute()
    {
        var (plan, _) = await PlanAsync(["Web/ForgeTrust.AppSurface.Web.Push/X.cs"], "coverage", fullCoverage: "false");

        Assert.Equal(["scoped-web-push"], plan.Profile.Producers.Select(producer => producer.Id));
    }

    [Theory]
    [InlineData("all", "true")]
    [InlineData("packages", "true")]
    [InlineData("native", "true")]
    [InlineData("coverage", "yes")]
    public async Task FullCoverage_IsOnlyABooleanOnTheCoverageLane(string scope, string value) =>
        await Assert.ThrowsAsync<ArgumentException>(() => PlanAsync(["Web/ForgeTrust.AppSurface.Web.Push/X.cs"], scope, value));

    [Fact]
    public void ResolveScope_RejectsFullCoverageOutsideTheCoverageLane()
    {
        var policy = ReadPolicy();

        Assert.Throws<ArgumentException>(() => RepositoryEvidenceWorkflow.ResolveScope(policy, [new("x.cs")], "packages", fullCoverage: true));
        Assert.Throws<ArgumentException>(() => RepositoryEvidenceWorkflow.ResolveScope(policy, [new("x.cs")], "unknown"));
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

        await Assert.ThrowsAnyAsync<Exception>(() => PlanAsync(["docs/x.md"], null, policyPath: path));
    }

    [Fact]
    public void ExpectedDeclaration_UsesTheScopedTemplateOnlyForScopedProducers()
    {
        var scoped = ScopedCoverageProducer.Declaration("scoped-x", new(["a/A.Tests/A.Tests.csproj"], [new("a/A/**", "A")]));

        Assert.Equal(EvidenceDigest.CanonicalSha256(scoped),
            EvidenceDigest.CanonicalSha256(RepositoryEvidenceWorkflow.ExpectedDeclaration(scoped)));
        Assert.Equal(RepositoryEvidenceWorkflow.Declaration("package-checks"),
            RepositoryEvidenceWorkflow.ExpectedDeclaration(RepositoryEvidenceWorkflow.Declaration("package-checks")), DeclarationComparer.Instance);
        Assert.Throws<ArgumentException>(() => RepositoryEvidenceWorkflow.ExpectedDeclaration(scoped with { Id = "x", CoverageScope = null }));
    }

    /// <summary>
    /// The routing guard. A scoped route may only answer for a directory whose every consumer, by containment, by a
    /// linked compile item or by a project reference, is executed by the route's declared test projects. Adding a
    /// project that references a routed package without declaring its tests fails here with the missing project.
    /// </summary>
    [Fact]
    public void ScopedRoutes_DeclareEveryTestProjectAffectedByTheirRoutedDirectories()
    {
        var graph = ProjectGraph.Load(_repository);
        var policy = ReadPolicy();
        var failures = new List<string>();
        var scopedProfiles = policy.Profiles.Where(profile => profile.Producers.Any(ScopedCoverageProducer.IsScoped)).ToArray();
        Assert.NotEmpty(scopedProfiles);
        foreach (var profile in scopedProfiles)
        {
            var producer = Assert.Single(profile.Producers, ScopedCoverageProducer.IsScoped);
            var scope = producer.CoverageScope!;
            var declared = scope.Projects.ToHashSet(StringComparer.Ordinal);
            foreach (var project in declared.Where(project => !graph.SolutionTests.Contains(project)))
                failures.Add($"{producer.Id}: declared project {project} is not a solution test project.");

            var sourceDirectories = new List<string>();
            foreach (var source in scope.Sources)
            {
                var directory = TrimGlob(source.Pattern);
                var project = graph.ProjectInDirectory(directory);
                if (directory is null || project is null)
                {
                    failures.Add($"{producer.Id}: source {source.Pattern} is not '<project directory>/**'.");
                    continue;
                }

                sourceDirectories.Add(directory);
                if (graph.AssemblyName(project) != source.Assembly)
                    failures.Add($"{producer.Id}: source {source.Pattern} declares {source.Assembly}, the project builds {graph.AssemblyName(project)}.");
                foreach (var nested in graph.Projects.Where(other => other != project && ProjectGraph.IsUnder(graph.Directory(other), directory)))
                    failures.Add($"{producer.Id}: source {source.Pattern} contains another project {nested}.");
            }

            var testDirectories = declared.Select(graph.Directory).ToArray();
            var routed = policy.Rules.Where(rule => rule.ProfileId == profile.Id).ToArray();
            Assert.NotEmpty(routed);
            var routedDirectories = new List<string>();
            foreach (var rule in routed)
            {
                var directory = RuleDirectory(rule.Pattern);
                if (directory is null || !(sourceDirectories.Contains(directory) || testDirectories.Contains(directory)))
                {
                    failures.Add($"{producer.Id}: rule {rule.Id} ({rule.Pattern}) routes paths outside its declared sources and test projects.");
                    continue;
                }

                routedDirectories.Add(directory);
            }

            foreach (var missing in graph.RequiredTests(routedDirectories).Where(test => !declared.Contains(test)))
                failures.Add($"{producer.Id}: add {missing} to coverageScope.projects; it compiles or references a routed directory.");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void ScopedRoutes_KeepProjectFilesOnTheRepositoryWideGate()
    {
        var policy = ReadPolicy();
        var sourceRules = policy.Rules.Where(rule => rule.Id.StartsWith("scoped-", StringComparison.Ordinal)
            && !rule.Id.StartsWith("scoped-tests-", StringComparison.Ordinal) && rule.Pattern.EndsWith("/**", StringComparison.Ordinal)).ToArray();

        Assert.NotEmpty(sourceRules);
        Assert.All(sourceRules, rule =>
        {
            var directory = rule.Pattern[..^3];
            Assert.Contains(policy.Rules, other => other.Pattern == directory + "/**/*.csproj" && other.ProfileId == "code" && other.Precedence > rule.Precedence);
        });
    }

    private static string? TrimGlob(string pattern) =>
        pattern.EndsWith("/**", StringComparison.Ordinal) && !pattern[..^3].Contains('*') ? pattern[..^3] : null;

    private static string? RuleDirectory(string pattern)
    {
        var index = pattern.IndexOf("/**", StringComparison.Ordinal);
        return index > 0 && !pattern[..index].Contains('*') ? pattern[..index] : null;
    }

    private EvidencePolicy ReadPolicy() =>
        EvidenceCanonicalJson.Deserialize<EvidencePolicy>(File.ReadAllBytes(TestPathUtils.PathUnder(_repository, PolicyPath)));

    private async Task<(EvidencePlan Plan, JsonElement Selection)> PlanAsync(string[] paths, string? scope, string? fullCoverage = null,
        string? policyPath = null)
    {
        var name = Guid.NewGuid().ToString("N");
        var pathsFile = TestPathUtils.PathUnder(_temporaryRoot, name + "-paths.json");
        await File.WriteAllBytesAsync(pathsFile, EvidenceCanonicalJson.Serialize(paths.Select(path => new NormalizedDiffPath(path)).ToArray()));
        var output = TestPathUtils.PathUnder(_temporaryRoot, name + "-plan");
        var options = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--operation"] = "plan",
            ["--policy"] = policyPath ?? TestPathUtils.PathUnder(_repository, PolicyPath),
            ["--changed-paths"] = pathsFile,
            ["--output"] = output,
        };
        if (scope is not null) options["--scope"] = scope;
        if (fullCoverage is not null) options["--full-coverage"] = fullCoverage;
        Assert.Equal(0, await RepositoryEvidenceWorkflow.RunAsync(options, CancellationToken.None));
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

    /// <summary>The repository's project references, linked items and assembly names, read from tracked project files.</summary>
    private sealed class ProjectGraph
    {
        private static readonly string[] LinkedItems = ["Compile", "Content", "None", "EmbeddedResource"];
        private readonly Dictionary<string, string[]> _references = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _links = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _assemblies = new(StringComparer.Ordinal);

        public IReadOnlyCollection<string> Projects => _references.Keys;

        public HashSet<string> SolutionTests { get; } = new(StringComparer.Ordinal);

        public static ProjectGraph Load(string repository)
        {
            var graph = new ProjectGraph();
            var solution = XDocument.Load(TestPathUtils.PathUnder(repository, "ForgeTrust.AppSurface.slnx"));
            foreach (var path in solution.Descendants("Project").Select(project => project.Attribute("Path")!.Value.Replace('\\', '/'))
                .Where(IsTest))
                graph.SolutionTests.Add(path);
            foreach (var file in System.IO.Directory.EnumerateFiles(repository, "*.csproj", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(repository, file).Replace('\\', '/');
                if (relative.Split('/').Any(segment => segment is "bin" or "obj" or "node_modules" or "TestResults" or ".git" or "artifacts"))
                    continue;
                var directory = Path.GetDirectoryName(relative)!.Replace('\\', '/');
                var document = XDocument.Load(file);
                graph._references[relative] = document.Descendants("ProjectReference")
                    .Select(item => Normalize(directory, item.Attribute("Include")!.Value)).ToArray();
                graph._links[relative] = document.Descendants().Where(item => LinkedItems.Contains(item.Name.LocalName))
                    .Select(item => item.Attribute("Include")?.Value.Replace('\\', '/'))
                    .Where(include => include is not null && include.StartsWith("..", StringComparison.Ordinal))
                    .Select(include => Normalize(directory, include!)).ToArray();
                graph._assemblies[relative] = document.Descendants("AssemblyName").FirstOrDefault()?.Value
                    ?? Path.GetFileNameWithoutExtension(file);
            }

            return graph;
        }

        public string Directory(string project) => Path.GetDirectoryName(project)!.Replace('\\', '/');

        public string AssemblyName(string project) => _assemblies[project];

        public string? ProjectInDirectory(string? directory) =>
            directory is null ? null : Projects.SingleOrDefault(project => Directory(project) == directory);

        public static bool IsUnder(string path, string directory) =>
            path == directory || path.StartsWith(directory + "/", StringComparison.Ordinal);

        /// <summary>Solution test projects that compile, link or transitively reference anything under the directories.</summary>
        public IEnumerable<string> RequiredTests(IReadOnlyCollection<string> directories)
        {
            var affected = Projects.Where(project => directories.Any(directory =>
                    IsUnder(Directory(project), directory) || IsUnder(directory, Directory(project)))
                || _links[project].Any(link => directories.Any(directory => IsUnder(link, directory)
                    || (link.Contains('*') && IsUnder(directory, link[..link.IndexOf('*')].TrimEnd('/'))))))
                .ToHashSet(StringComparer.Ordinal);
            return SolutionTests.Where(test => affected.Contains(test) || Closure(test).Overlaps(affected));
        }

        private HashSet<string> Closure(string project)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>([project]);
            while (pending.TryPop(out var current))
                foreach (var reference in _references.GetValueOrDefault(current, []))
                    if (seen.Add(reference))
                        pending.Push(reference);
            return seen;
        }

        private static bool IsTest(string path) =>
            path.EndsWith(".Tests.csproj", StringComparison.Ordinal) || path.EndsWith(".IntegrationTests.csproj", StringComparison.Ordinal);

        private static string Normalize(string directory, string include)
        {
            var parts = new List<string>();
            foreach (var segment in (directory + "/" + include.Replace('\\', '/')).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "..") parts.RemoveAt(parts.Count - 1);
                else if (segment != ".") parts.Add(segment);
            }

            return string.Join('/', parts);
        }
    }
}
