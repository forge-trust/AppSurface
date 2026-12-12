using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>
/// Generates the scoped patch coverage routes in <c>.github/evidence.policy.json</c> from the hand-chosen areas in
/// <c>.github/scoped-coverage-areas.json</c> and the tracked project graph, and checks that the checked-in policy is current.
/// </summary>
/// <remarks>
/// <para>
/// Only the area list is authored, including each area's <c>extraTests</c>: tests that open or run an area file by path,
/// which no project reference shows. Everything else is derived: each area's affected test projects, its source patterns
/// and assembly names, one test-only route per solution test project, and the routing rules. Area profiles copy the
/// policy's own <c>packages</c> profile producers and obligations, so package checks have one definition. Generated
/// profiles and rules are the policy's <c>scoped-</c> tail; hand-written entries before it are never touched.
/// </para>
/// <para>
/// Run <c>--operation scoped-routes --mode write</c> after editing the area list or any project reference, and commit the
/// regenerated policy. <c>--mode check</c>, the default, fails when the checked-in policy differs from the generated one.
/// Generation also fails when an area directory is not exactly one project, contains another project, has no affected
/// test project or holds an assembly its tests cannot instrument, when an <c>extraTests</c> entry is not a solution test
/// project or is already derived, when a solution test project references no instrumentable source project to anchor its
/// route, or when a hand-written rule or profile uses a generated route.
/// </para>
/// </remarks>
internal static partial class ScopedCoverageRoutes
{
    /// <summary>The authored area list, relative to the repository root.</summary>
    internal const string AreasPath = ".github/scoped-coverage-areas.json";

    /// <summary>The evidence policy that receives the generated routes, relative to the repository root.</summary>
    internal const string PolicyPath = ".github/evidence.policy.json";

    /// <summary>A rule precedence above the broad source rules, so a mapped area wins over the code profile.</summary>
    internal const int RoutePrecedence = 40;

    /// <summary>A rule precedence above <see cref="RoutePrecedence"/>, so project files, lock files and docs inside a route keep their profiles.</summary>
    internal const int OverridePrecedence = 50;

    private const string Rationale =
        "Require the declared affected test projects to pass and changed lines in the declared sources to meet the 95/85 patch gates.";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>One authored area: a route id and the source directories it answers for.</summary>
    /// <param name="Id">The route suffix; the profile and producer id is <c>scoped-</c> plus this value.</param>
    /// <param name="Directories">Repository-relative project directories, one project each.</param>
    /// <param name="ExtraTests">
    /// Solution test projects that open or run files in the directories by path, such as <c>dotnet run --project</c> on an
    /// example. Leave it empty unless such a test exists; when the test suite is slow, drop the area instead.
    /// </param>
    internal sealed record Area(string Id, IReadOnlyList<string> Directories, IReadOnlyList<string> ExtraTests);

    /// <summary>Generated routes, or the problems that prevented them.</summary>
    /// <param name="Profiles">The generated scoped profiles, in area order then test project order.</param>
    /// <param name="Rules">The generated rules, in the same order.</param>
    /// <param name="Problems">Human-readable reasons generation is unsafe; empty when the routes can be written.</param>
    internal sealed record Generation(JsonArray Profiles, JsonArray Rules, IReadOnlyList<string> Problems);

    /// <summary>Runs <c>--operation scoped-routes [--repository root] [--mode check|write]</c>.</summary>
    /// <returns>Zero when the policy is current (check) or was written (write); one otherwise.</returns>
    internal static async Task<int> RunAsync(IReadOnlyDictionary<string, string> options, CancellationToken cancellationToken)
    {
        string[] allowed = ["--operation", "--repository", "--mode"];
        if (options.Keys.Except(allowed, StringComparer.Ordinal).Any()) throw new ArgumentException("Unsupported scoped-routes option.");
        var mode = options.GetValueOrDefault("--mode", "check");
        if (mode is not ("check" or "write")) throw new ArgumentException("--mode must be check or write.");
        var repository = Path.GetFullPath(options.GetValueOrDefault("--repository", Directory.GetCurrentDirectory()));
        var graph = await RepositoryProjectGraph.LoadAsync(repository, cancellationToken);
        var policyFile = PathUtils.PathUnder(repository, PolicyPath.Split('/'));
        var current = await File.ReadAllBytesAsync(policyFile, cancellationToken);
        var areas = ReadAreas(await File.ReadAllBytesAsync(PathUtils.PathUnder(repository, AreasPath.Split('/')), cancellationToken));
        var (rendered, generation) = Render(current, areas, graph);
        foreach (var problem in generation.Problems) Console.Error.WriteLine("scoped-routes: " + problem);
        if (generation.Problems.Count > 0) return 1;
        Console.WriteLine($"Scoped routes: {generation.Profiles.Count} profiles, {generation.Rules.Count} rules.");
        if (current.AsSpan().SequenceEqual(rendered))
        {
            Console.WriteLine("The checked-in evidence policy matches the generated scoped routes.");
            return 0;
        }

        if (mode == "write")
        {
            await File.WriteAllBytesAsync(policyFile, rendered, cancellationToken);
            Console.WriteLine("Wrote regenerated scoped routes to " + PolicyPath + ".");
            return 0;
        }

        Console.Error.WriteLine("scoped-routes: " + PolicyPath + " is stale. Run --operation scoped-routes --mode write and commit the result.");
        return 1;
    }

    /// <summary>Parses the authored area list.</summary>
    /// <exception cref="InvalidDataException">The file is not an object with an <c>areas</c> array of ids and directories.</exception>
    internal static IReadOnlyList<Area> ReadAreas(ReadOnlySpan<byte> json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("The scoped coverage area list must be a JSON object.");
        if (root["areas"] is not JsonArray areas) throw new InvalidDataException("The scoped coverage area list needs an areas array.");
        var result = areas.Select(node => new Area(
                node?["id"]?.GetValue<string>() ?? throw new InvalidDataException("Every scoped coverage area needs an id."),
                (node["directories"] as JsonArray)?.Select(directory => directory!.GetValue<string>()).ToArray()
                    ?? throw new InvalidDataException("Every scoped coverage area needs a directories array."),
                node["extraTests"] switch
                {
                    null => [],
                    JsonArray tests => tests.Select(test => test!.GetValue<string>()).ToArray(),
                    _ => throw new InvalidDataException("A scoped coverage area's extraTests must be an array."),
                }))
            .ToArray();
        if (result.Select(area => area.Id).Distinct(StringComparer.Ordinal).Count() != result.Length)
            throw new InvalidDataException("Scoped coverage area ids must be unique.");
        return result;
    }

    /// <summary>Replaces the policy's generated <c>scoped-</c> tail and returns the canonical indented bytes.</summary>
    /// <param name="policy">The current policy bytes.</param>
    /// <param name="areas">The authored areas.</param>
    /// <param name="graph">The tracked project graph.</param>
    /// <returns>The rendered policy and the generation it holds; the bytes are meaningless when problems exist.</returns>
    internal static (byte[] Policy, Generation Generation) Render(ReadOnlySpan<byte> policy, IReadOnlyList<Area> areas, RepositoryProjectGraph graph)
    {
        var root = JsonNode.Parse(policy)!.AsObject();
        var profiles = root["profiles"]!.AsArray();
        var rules = root["rules"]!.AsArray();
        var packages = profiles.Single(profile => profile!["id"]!.GetValue<string>() == "packages")!;
        var generation = Generate(areas, graph, packages);
        RemoveGenerated(profiles);
        RemoveGenerated(rules);
        generation = generation with { Problems = [.. generation.Problems, .. FindHandWrittenRouteUses(profiles, rules)] };
        foreach (var profile in generation.Profiles) profiles.Add(profile!.DeepClone());
        foreach (var rule in generation.Rules) rules.Add(rule!.DeepClone());
        // Match the checked-in file: two-space indentation, LF line endings and one trailing newline.
        var text = root.ToJsonString(WriteOptions).ReplaceLineEndings("\n") + "\n";
        return (Encoding.UTF8.GetBytes(text), generation);
    }

    /// <summary>Derives every scoped profile and rule from the areas and the project graph.</summary>
    /// <param name="areas">The authored areas, in output order.</param>
    /// <param name="graph">The tracked project graph.</param>
    /// <param name="packagesProfile">The policy's <c>packages</c> profile, whose producers and obligations area routes copy.</param>
    internal static Generation Generate(IReadOnlyList<Area> areas, RepositoryProjectGraph graph, JsonNode packagesProfile)
    {
        var problems = new List<string>();
        var profiles = new JsonArray();
        var rules = new JsonArray();
        var sourceProjects = graph.Projects.Where(project => !RepositorySolution.IsTestProject(project)).ToArray();
        foreach (var area in areas)
        {
            var id = ScopedCoverageProducer.IdPrefix + area.Id;
            var sources = sourceProjects.Where(project => area.Directories.Contains(RepositoryProjectGraph.DirectoryOf(project))).ToArray();
            foreach (var directory in area.Directories.Where(directory =>
                         sources.Count(project => RepositoryProjectGraph.DirectoryOf(project) == directory) != 1))
                problems.Add($"{area.Id}: {directory} must hold exactly one source project.");
            foreach (var nested in graph.Projects.Where(project => area.Directories.Any(directory =>
                         RepositoryProjectGraph.IsUnder(RepositoryProjectGraph.DirectoryOf(project), directory)
                         && RepositoryProjectGraph.DirectoryOf(project) != directory)))
                problems.Add($"{area.Id}: {nested} is nested inside a routed directory.");
            var derived = graph.RequiredTests(area.Directories);
            foreach (var extra in area.ExtraTests)
            {
                if (!graph.SolutionTests.Contains(extra)) problems.Add($"{area.Id}: extra test {extra} is not a solution test project.");
                else if (derived.Contains(extra)) problems.Add($"{area.Id}: extra test {extra} is already derived; remove it from extraTests.");
            }

            var tests = derived.Union(area.ExtraTests, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (tests.Length == 0) problems.Add($"{area.Id}: no solution test project covers it.");
            else
                foreach (var source in sources.Where(source => !graph.IsInstrumentedBy(source, tests)))
                    problems.Add($"{area.Id}: no test in the route can report coverage for {source}.");

            var profile = Profile(id, tests, sources.Select(project => graph[project]));
            foreach (var producer in packagesProfile["producers"]!.AsArray()) profile["producers"]!.AsArray().Add(producer!.DeepClone());
            foreach (var obligation in packagesProfile["obligations"]!.AsArray()) profile["obligations"]!.AsArray().Add(obligation!.DeepClone());
            profiles.Add(profile);
            foreach (var directory in area.Directories)
            {
                rules.Add(Rule($"{id}:{directory}", directory + "/**", id, RoutePrecedence));
                AddDependencyRules(rules, $"{id}:{directory}", directory, "code");
                rules.Add(Rule($"{id}:{directory}:docs", directory + "/**/*.md", "packages", OverridePrecedence));
            }
        }

        foreach (var test in graph.SolutionTests)
        {
            var anchor = graph.Contains(test)
                ? graph[test].References.Where(reference => !RepositorySolution.IsTestProject(reference) && graph.Contains(reference)
                        && graph.IsInstrumentedBy(reference, [test]))
                    .Order(StringComparer.Ordinal).FirstOrDefault()
                : null;
            if (anchor is null)
            {
                problems.Add($"{test}: a test-only route needs a referenced source project that its coverage report can name.");
                continue;
            }

            var id = ScopedCoverageProducer.IdPrefix + "tests-" + TestSlug(test);
            var directory = RepositoryProjectGraph.DirectoryOf(test);
            profiles.Add(Profile(id, graph.RequiredTests([directory]), [graph[anchor]]));
            rules.Add(Rule(id, directory + "/**", id, RoutePrecedence));
            AddDependencyRules(rules, id, directory, "coverage");
        }

        return new Generation(profiles, rules, problems);
    }

    /// <summary>The route slug of a test project: its file name, lower-cased, without the repository prefixes.</summary>
    internal static string TestSlug(string testProject)
    {
        var name = Path.GetFileNameWithoutExtension(testProject).ToLowerInvariant()
            .Replace("forgetrust.appsurface.", string.Empty, StringComparison.Ordinal)
            .Replace("forgetrust.", string.Empty, StringComparison.Ordinal);
        return NonSlugCharacters().Replace(name, "-").Trim('-');
    }

    private static JsonObject Profile(string id, IReadOnlyList<string> tests, IEnumerable<RepositoryProject> sources)
    {
        var scope = new EvidenceCoverageScope(tests,
            sources.OrderBy(project => project.Path, StringComparer.Ordinal)
                .Select(project => new EvidenceCoverageScopeSource(RepositoryProjectGraph.DirectoryOf(project.Path) + "/**", project.AssemblyName))
                .ToArray());
        var declaration = ScopedCoverageProducer.Declaration(id, scope);
        return new JsonObject
        {
            ["id"] = id,
            ["scope"] = "Targeted",
            ["resources"] = new JsonArray(),
            ["producers"] = new JsonArray(ProducerJson(declaration)),
            ["obligations"] = new JsonArray(new JsonObject
            {
                ["id"] = id + "-0",
                ["riskClass"] = "repository-change",
                ["rationale"] = Rationale,
                ["requiredProducerIds"] = new JsonArray(id),
                ["requiredAssertionId"] = EvidenceScopedCoverageContract.AssertionId,
            }),
        };
    }

    // Written field by field in the policy file's camelCase order; every value comes from the one declaration template.
    private static JsonObject ProducerJson(EvidenceProducerDeclaration declaration)
    {
        var scope = declaration.CoverageScope!;
        return new JsonObject
        {
            ["id"] = declaration.Id,
            ["kind"] = declaration.Kind,
            ["version"] = declaration.Version,
            ["requiredResources"] = new JsonArray(declaration.RequiredResources.Select(resource => (JsonNode)JsonValue.Create(resource)!).ToArray()),
            ["assertionIds"] = new JsonArray(declaration.AssertionIds.Select(assertion => (JsonNode)JsonValue.Create(assertion)!).ToArray()),
            ["artifactSlots"] = new JsonArray(declaration.ArtifactSlots.Select(slot => (JsonNode)new JsonObject
            {
                ["logicalName"] = slot.LogicalName,
                ["relativeRoot"] = slot.RelativeRoot,
                ["mediaType"] = slot.MediaType,
                ["required"] = slot.Required,
                ["maximumBytes"] = slot.MaximumBytes,
            }).ToArray()),
            ["timeoutSeconds"] = declaration.TimeoutSeconds,
            ["coverageScope"] = new JsonObject
            {
                ["projects"] = new JsonArray(scope.Projects.Select(project => (JsonNode)JsonValue.Create(project)!).ToArray()),
                ["sources"] = new JsonArray(scope.Sources.Select(source => (JsonNode)new JsonObject
                {
                    ["pattern"] = source.Pattern,
                    ["assembly"] = source.Assembly,
                }).ToArray()),
                ["minPatchLinePercent"] = JsonValue.Create(scope.MinPatchLinePercent),
                ["minPatchBranchPercent"] = JsonValue.Create(scope.MinPatchBranchPercent),
                ["patchLineMode"] = JsonValue.Create(scope.PatchLineMode),
                ["tolerancePercent"] = JsonValue.Create(scope.TolerancePercent),
            },
        };
    }

    // Repository-wide tests read every project and lock file, so a scoped run cannot answer for a change to one.
    private static void AddDependencyRules(JsonArray rules, string idPrefix, string directory, string profileId)
    {
        rules.Add(Rule(idPrefix + ":project", directory + "/**/*.csproj", profileId, OverridePrecedence));
        rules.Add(Rule(idPrefix + ":lock", directory + "/**/packages*.lock.json", profileId, OverridePrecedence));
    }

    private static JsonObject Rule(string id, string pattern, string profileId, int precedence) => new()
    {
        ["id"] = id,
        ["pattern"] = pattern,
        ["profileId"] = profileId,
        ["precedence"] = precedence,
    };

    // A scoped run passes when its own sources do, whatever else changed. A hand-written rule or profile that reuses a route
    // could therefore send unrelated paths to it and leave them unchecked.
    private static IEnumerable<string> FindHandWrittenRouteUses(JsonArray profiles, JsonArray rules)
    {
        foreach (var rule in rules.Where(rule => IsGenerated(rule!["profileId"]!)))
            yield return $"rule {rule!["id"]}: only generated rules may select {rule["profileId"]}.";
        foreach (var profile in profiles)
            foreach (var producer in (profile!["producers"] as JsonArray ?? []).Where(producer => IsGenerated(producer!["id"]!)))
                yield return $"profile {profile["id"]}: only generated profiles may run {producer!["id"]}.";
    }

    private static bool IsGenerated(JsonNode id) => id.GetValue<string>().StartsWith(ScopedCoverageProducer.IdPrefix, StringComparison.Ordinal);

    // A generated profile or rule is exactly one whose id starts with the scoped prefix.
    private static void RemoveGenerated(JsonArray entries)
    {
        for (var index = entries.Count - 1; index >= 0; index--)
            if (IsGenerated(entries[index]!["id"]!))
                entries.RemoveAt(index);
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlugCharacters();
}
