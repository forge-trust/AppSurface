using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>
/// Covers the scoped coverage route generator: the checked-in policy must equal its output, and every derivation and
/// failure branch is exercised on a small synthetic graph or a temporary Git repository.
/// </summary>
[Collection("Native evidence program")]
public sealed class ScopedCoverageRoutesTests : IDisposable
{
    private const string PackagesProfile = """
        {"id":"packages","scope":"Targeted","resources":[],"producers":[{"id":"package-checks"}],
         "obligations":[{"id":"package-checks-0"},{"id":"package-checks-1"}]}
        """;

    private readonly string _repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
    private readonly string _root = Directory.CreateTempSubdirectory("scoped-routes-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task CheckedInPolicy_IsExactlyTheGeneratedRoutes()
    {
        var graph = await RepositoryProjectGraph.LoadAsync(_repository, CancellationToken.None);
        var policy = await File.ReadAllBytesAsync(TestPathUtils.PathUnder(_repository, ".github", "evidence.policy.json"));
        var areas = ScopedCoverageRoutes.ReadAreas(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(_repository, ".github", "scoped-coverage-areas.json")));

        var (rendered, generation) = ScopedCoverageRoutes.Render(policy, areas, graph);

        Assert.Empty(generation.Problems);
        Assert.True(policy.AsSpan().SequenceEqual(rendered),
            "The evidence policy is stale. Run: dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation -- --operation scoped-routes --mode write");
    }

    [Fact]
    public void Generate_DerivesAreaAndTestRoutesFromReferencesAndLinks()
    {
        var graph = Graph(
            Project("lib/A/A.csproj"),
            Project("lib/A.Tests/A.Tests.csproj", references: ["lib/A/A.csproj"]),
            Project("lib/A.Extra.Tests/A.Extra.Tests.csproj", references: ["lib/A.Tests/A.Tests.csproj", "lib/Other/Other.csproj"]),
            Project("lib/Linker.Tests/Linker.Tests.csproj", references: ["lib/Other/Other.csproj"], links: ["lib/A/Shared.cs"]),
            Project("lib/Glob.Tests/Glob.Tests.csproj", references: ["lib/Other/Other.csproj"], links: ["lib/A/*.cs"]),
            Project("lib/Other/Other.csproj", assembly: "Custom.Other"),
            Project("lib/Unrelated.Tests/Unrelated.Tests.csproj", references: ["lib/Other/Other.csproj"]));

        var generation = ScopedCoverageRoutes.Generate([new("a", ["lib/A"])], graph, JsonNode.Parse(PackagesProfile)!);

        Assert.Empty(generation.Problems);
        var area = generation.Profiles[0]!;
        Assert.Equal("scoped-a", area["id"]!.GetValue<string>());
        var producers = area["producers"]!.AsArray();
        Assert.Equal(["scoped-a", "package-checks"], producers.Select(producer => producer!["id"]!.GetValue<string>()));
        Assert.Equal(["scoped-a-0", "package-checks-0", "package-checks-1"],
            area["obligations"]!.AsArray().Select(obligation => obligation!["id"]!.GetValue<string>()));
        var scope = producers[0]!["coverageScope"]!;
        Assert.Equal(["lib/A.Extra.Tests/A.Extra.Tests.csproj", "lib/A.Tests/A.Tests.csproj", "lib/Glob.Tests/Glob.Tests.csproj",
                "lib/Linker.Tests/Linker.Tests.csproj"],
            scope["projects"]!.AsArray().Select(project => project!.GetValue<string>()));
        Assert.Equal("lib/A/**", scope["sources"]![0]!["pattern"]!.GetValue<string>());
        Assert.Equal(95, scope["minPatchLinePercent"]!.GetValue<decimal>());
        Assert.Equal(["scoped-a:lib/A", "scoped-a:lib/A:project", "scoped-a:lib/A:docs"],
            generation.Rules.Take(3).Select(rule => rule!["id"]!.GetValue<string>()));
        Assert.Equal(["scoped-a", "code", "packages"], generation.Rules.Take(3).Select(rule => rule!["profileId"]!.GetValue<string>()));
        Assert.Equal([40, 50, 50], generation.Rules.Take(3).Select(rule => rule!["precedence"]!.GetValue<int>()));

        // Every solution test project gets a test-only route anchored on its first referenced source project.
        var testRoutes = generation.Profiles.Skip(1).ToDictionary(profile => profile!["id"]!.GetValue<string>(), profile => profile!);
        Assert.Equal(["scoped-tests-a-extra-tests", "scoped-tests-a-tests", "scoped-tests-glob-tests", "scoped-tests-linker-tests",
            "scoped-tests-unrelated-tests"], testRoutes.Keys);
        var aTests = testRoutes["scoped-tests-a-tests"]["producers"]![0]!["coverageScope"]!;
        Assert.Equal(["lib/A.Extra.Tests/A.Extra.Tests.csproj", "lib/A.Tests/A.Tests.csproj"],
            aTests["projects"]!.AsArray().Select(project => project!.GetValue<string>()));
        Assert.Equal("Custom.Other", testRoutes["scoped-tests-unrelated-tests"]["producers"]![0]!["coverageScope"]!["sources"]![0]!["assembly"]!.GetValue<string>());
        Assert.Single(testRoutes["scoped-tests-a-tests"]["producers"]!.AsArray());
    }

    [Fact]
    public void Generate_ReportsEveryUnsafeAreaAndUnanchoredTestProject()
    {
        var graph = Graph(
            Project("lib/A/A.csproj"),
            Project("lib/A/Nested/Nested.csproj"),
            Project("lib/Lonely/Lonely.csproj"),
            Project("lib/Orphan.Tests/Orphan.Tests.csproj", references: ["lib/Orphan.Helpers.Tests/Orphan.Helpers.Tests.csproj"]));

        var generation = ScopedCoverageRoutes.Generate(
            [new("nested", ["lib/A"]), new("missing", ["lib/Missing"]), new("lonely", ["lib/Lonely"])],
            graph, JsonNode.Parse(PackagesProfile)!);

        Assert.Contains(generation.Problems, problem => problem.StartsWith("nested: lib/A/Nested/Nested.csproj is nested", StringComparison.Ordinal));
        Assert.Contains(generation.Problems, problem => problem.StartsWith("missing: every directory must hold exactly one source project", StringComparison.Ordinal));
        Assert.Contains("lonely: no solution test project covers it.", generation.Problems);
        Assert.Contains("lib/Orphan.Tests/Orphan.Tests.csproj: a test-only route needs a referenced source project to anchor it.", generation.Problems);
    }

    [Fact]
    public void Generate_ReportsASolutionTestProjectThatIsNotTracked()
    {
        var graph = new RepositoryProjectGraph([Project("lib/A/A.csproj")], ["lib/Untracked.Tests/Untracked.Tests.csproj"]);

        var generation = ScopedCoverageRoutes.Generate([], graph, JsonNode.Parse(PackagesProfile)!);

        Assert.Equal(["lib/Untracked.Tests/Untracked.Tests.csproj: a test-only route needs a referenced source project to anchor it."],
            generation.Problems);
    }

    [Theory]
    [InlineData("Cli/ForgeTrust.AppSurface.Cli.Tests/ForgeTrust.AppSurface.Cli.Tests.csproj", "cli-tests")]
    [InlineData("Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj", "razorwire-integrationtests")]
    [InlineData("examples/x/AspireAppHostExample.Tests.csproj", "aspireapphostexample-tests")]
    public void TestSlug_DropsRepositoryPrefixesAndPunctuation(string project, string slug) =>
        Assert.Equal(slug, ScopedCoverageRoutes.TestSlug(project));

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"areas":[{"directories":["a"]}]}""")]
    [InlineData("""{"areas":[{"id":"a"}]}""")]
    [InlineData("""{"areas":[{"id":"a","directories":["a"]},{"id":"a","directories":["b"]}]}""")]
    public void ReadAreas_RejectsMalformedAreaLists(string json) =>
        Assert.Throws<InvalidDataException>(() => ScopedCoverageRoutes.ReadAreas(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Render_ReplacesOnlyTheGeneratedTailAndKeepsHandWrittenEntries()
    {
        var policy = $$"""
            {"id":"p","profiles":[{{PackagesProfile}},{"id":"scoped-stale"}],
             "rules":[{"id":"keep","pattern":"**","profileId":"packages","precedence":1},{"id":"scoped-stale","pattern":"x/**","profileId":"scoped-stale","precedence":40}]}
            """;
        var graph = Graph(Project("lib/A/A.csproj"), Project("lib/A.Tests/A.Tests.csproj", references: ["lib/A/A.csproj"]));

        var (rendered, generation) = ScopedCoverageRoutes.Render(Encoding.UTF8.GetBytes(policy), [new("a", ["lib/A"])], graph);

        Assert.Empty(generation.Problems);
        var text = Encoding.UTF8.GetString(rendered);
        Assert.EndsWith("}\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
        Assert.StartsWith("{\n  \"id\": \"p\",", text, StringComparison.Ordinal);
        var root = JsonNode.Parse(rendered)!;
        Assert.Equal(["packages", "scoped-a", "scoped-tests-a-tests"], root["profiles"]!.AsArray().Select(profile => profile!["id"]!.GetValue<string>()));
        Assert.Equal("keep", root["rules"]![0]!["id"]!.GetValue<string>());
        Assert.DoesNotContain(root["rules"]!.AsArray(), rule => rule!["id"]!.GetValue<string>() == "scoped-stale");
    }

    [Fact]
    public void ReadProject_NormalizesReferencesAndLinksAndFallsBackToTheFileName()
    {
        var directory = TestPathUtils.PathUnder(_root, "graph", "lib", "A.Tests");
        Directory.CreateDirectory(directory);
        File.WriteAllText(TestPathUtils.PathUnder(directory, "A.Tests.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="..\A\A.csproj" />
                <Compile Include="../Shared/**/*.cs" />
                <Content Include="local.json" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(TestPathUtils.PathUnder(directory, "Named.csproj"),
            "<Project><PropertyGroup><AssemblyName> Custom.Name </AssemblyName></PropertyGroup></Project>");
        File.WriteAllText(TestPathUtils.PathUnder(directory, "Escape.csproj"), """<Project><ItemGroup><ProjectReference Include="../../../../x.csproj" /></ItemGroup></Project>""");
        var root = TestPathUtils.PathUnder(_root, "graph");

        var project = RepositoryProjectGraph.ReadProject(root, "lib/A.Tests/A.Tests.csproj");

        Assert.Equal(["lib/A/A.csproj"], project.References);
        Assert.Equal(["lib/Shared/**/*.cs"], project.LinkedItems);
        Assert.Equal("A.Tests", project.AssemblyName);
        Assert.Equal("Custom.Name", RepositoryProjectGraph.ReadProject(root, "lib/A.Tests/Named.csproj").AssemblyName);
        Assert.Throws<InvalidDataException>(() => RepositoryProjectGraph.ReadProject(root, "lib/A.Tests/Escape.csproj"));
        Assert.Equal(string.Empty, RepositoryProjectGraph.DirectoryOf("root.csproj"));
    }

    [Fact]
    public async Task RunAsync_ChecksWritesAndRefusesUnsafeOrUnknownInput()
    {
        var repository = await CreateRepositoryAsync();
        var policyPath = TestPathUtils.PathUnder(repository, ".github", "evidence.policy.json");
        Dictionary<string, string> Options(string? mode = null)
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal) { ["--operation"] = "scoped-routes", ["--repository"] = repository };
            if (mode is not null) options["--mode"] = mode;
            return options;
        }

        // The seeded policy has no routes yet, so the default check reports it stale and leaves it alone.
        var seeded = await File.ReadAllBytesAsync(policyPath);
        Assert.Equal(1, await ScopedCoverageRoutes.RunAsync(Options(), CancellationToken.None));
        Assert.Equal(seeded, await File.ReadAllBytesAsync(policyPath));

        Assert.Equal(0, await ScopedCoverageRoutes.RunAsync(Options("write"), CancellationToken.None));
        Assert.Contains("scoped-tests-a-tests", await File.ReadAllTextAsync(policyPath));
        Assert.Equal(0, await ScopedCoverageRoutes.RunAsync(Options("check"), CancellationToken.None));
        Assert.Equal(0, await ScopedCoverageRoutes.RunAsync(Options("write"), CancellationToken.None));

        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository, ".github", "scoped-coverage-areas.json"),
            """{"areas":[{"id":"missing","directories":["lib/Missing"]}]}""");
        var written = await File.ReadAllBytesAsync(policyPath);
        Assert.Equal(1, await ScopedCoverageRoutes.RunAsync(Options("write"), CancellationToken.None));
        Assert.Equal(written, await File.ReadAllBytesAsync(policyPath));

        await Assert.ThrowsAsync<ArgumentException>(() => ScopedCoverageRoutes.RunAsync(Options("fix"), CancellationToken.None));
        var unknown = Options();
        unknown["--output"] = _root;
        await Assert.ThrowsAsync<ArgumentException>(() => ScopedCoverageRoutes.RunAsync(unknown, CancellationToken.None));
    }

    private async Task<string> CreateRepositoryAsync()
    {
        var repository = TestPathUtils.PathUnder(_root, "repository");
        Directory.CreateDirectory(TestPathUtils.PathUnder(repository, ".github"));
        Directory.CreateDirectory(TestPathUtils.PathUnder(repository, "lib", "A"));
        Directory.CreateDirectory(TestPathUtils.PathUnder(repository, "lib", "A.Tests"));
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository, "ForgeTrust.AppSurface.slnx"),
            """<Solution><Project Path="lib/A/A.csproj" /><Project Path="lib\A.Tests\A.Tests.csproj" /></Solution>""");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository, "lib", "A", "A.csproj"), "<Project />");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository, "lib", "A.Tests", "A.Tests.csproj"),
            """<Project><ItemGroup><ProjectReference Include="../A/A.csproj" /></ItemGroup></Project>""");
        // Untracked projects are invisible to the generator until they are added to the index.
        Directory.CreateDirectory(TestPathUtils.PathUnder(repository, "lib", "Untracked"));
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository, "lib", "Untracked", "Untracked.csproj"), "<Project />");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository, ".github", "evidence.policy.json"),
            $$"""{"id":"p","profiles":[{{PackagesProfile}}],"rules":[]}""" + "\n");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository, ".github", "scoped-coverage-areas.json"),
            """{"areas":[{"id":"a","directories":["lib/A"]}]}""");
        await GitAsync(repository, "init", "-q");
        await GitAsync(repository, "add", "ForgeTrust.AppSurface.slnx", "lib/A/A.csproj", "lib/A.Tests/A.Tests.csproj");
        return repository;
    }

    private static RepositoryProjectGraph Graph(params RepositoryProject[] projects) =>
        new(projects, projects.Select(project => project.Path).Where(RepositoryProjectGraph.IsTestProject));

    private static RepositoryProject Project(string path, string[]? references = null, string[]? links = null, string? assembly = null) =>
        new(path, references ?? [], links ?? [], assembly ?? Path.GetFileNameWithoutExtension(path));

    private static async Task GitAsync(string workingDirectory, params string[] arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException(await error);
    }
}
