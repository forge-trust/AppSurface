using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;
using Microsoft.CodeAnalysis;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyCompilerPaths;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyProjectGraph;

namespace ForgeTrust.AppSurface.Evidence.Validation;

internal static partial class PathPolicyCompilation
{
    /// <summary>Collects compiler inputs for one Release solution build and maps them back to inventory owners.</summary>
    /// <param name="workspace">Isolated inventory and supplemental builds for this snapshot.</param>
    /// <param name="build">Selects the shared checkout or filtered baseline and its working directory.</param>
    /// <param name="requested">Absolute inventory paths mapped to their committed Git spelling.</param>
    private sealed class SolutionCapture(CompilerWorkspace workspace, PathPolicySolutionBuild build, IReadOnlyDictionary<string, string> requested)
    {
        private readonly string _directory = PathUtils.PathUnder(workspace.ScratchRoot, Guid.NewGuid().ToString("N"));
        private readonly ResponseFileLookup _responses = new(workspace.SnapshotRoot);
        private string Import => PathPolicyBatchRequest.CaptureTargets(_directory);

        // Coverage reads these paths from the shared PDB after scratch cleanup. Keep them under
        // the owning project's obj, with a fresh directory because CoreCompile leaves old files.
        private string GeneratorOutput(ProjectCaptureKey key) =>
            PathUtils.PathUnder(Path.GetDirectoryName(key.ProjectPath)!, "obj", "path-policy",
                Path.GetFileName(_directory), key.ArtifactStem);

        /// <summary>Captures selected owners, leaving missing responses for supplemental builds.</summary>
        /// <remarks>Fixture owners also need the original compilation to bind their separately staged sources.</remarks>
        internal async Task RunAsync(PathPolicyProjectGraph graph, IReadOnlySet<ProjectCaptureKey> selected,
            IReadOnlySet<ProjectCaptureKey> fixtureOwners, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_directory);
            var owners = await WriteTargetsAsync(graph, selected, cancellationToken);
            var solution = RepositorySolution.PathIn(build.Root);
            if (!build.IsShared)
            {
                var filter = await WriteBaselineFilterAsync(solution, owners.Values, cancellationToken);
                if (filter is null)
                    return;
                solution = filter;
            }

            // Docs packs write to the committed snapshot. Only the live checkout builds elsewhere.
            // Join before supplemental restores, including when either operation fails.
            var prepareDocs = build.IsShared && selected.Any(key => workspace.ProjectSettings.RequiresDocsFeed(
                PathPolicyFixtureFeed.GetPackageFamily(workspace.OwnerFor(key).EntryPath)));
            await Task.WhenAll(BuildAsync(solution, cancellationToken),
                prepareDocs ? workspace.GetDocsFeedAsync(cancellationToken) : Task.CompletedTask);
            await RecordCapturesAsync(owners, fixtureOwners, cancellationToken);
        }

        /// <summary>Leaves projects that need a private package feed or an entry response file to supplemental capture.</summary>
        private bool CanUseSolutionBuild(ProjectInventory project) =>
            PathPolicyFixtureFeed.GetPackageFamily(RelativePath(workspace.SnapshotRoot, project.ProjectPath)) is null
            && !_responses.AppliesTo(project.ProjectPath);

        /// <summary>Writes analyzer requests and returns the mapping from build keys to snapshot keys.</summary>
        private async Task<Dictionary<ProjectCaptureKey, ProjectCaptureKey>> WriteTargetsAsync(
            PathPolicyProjectGraph graph, IReadOnlySet<ProjectCaptureKey> selected, CancellationToken cancellationToken)
        {
            const string baselineOwner = "_AppSurfacePathPolicyBaselineOwner";
            const string noErrorLog = "'$(ErrorLog)' == ''";
            var targets = new XElement("Project");
            var owners = new Dictionary<ProjectCaptureKey, ProjectCaptureKey>();
            foreach (var project in graph.Projects.Values.Where(CanUseSolutionBuild))
            {
                foreach (var context in project.Contexts)
                {
                    var key = new ProjectCaptureKey(project.ProjectPath, context.TargetFramework);
                    if (!selected.Contains(key))
                        continue;
                    var owner = workspace.OwnerFor(key);
                    var buildKey = new ProjectCaptureKey(PathUtils.PathUnder(build.Root, owner.EntryPath.Split('/')), key.TargetFramework);
                    // Keep owners with only target-added inputs eligible for reconstruction.
                    owners.Add(buildKey, key);
                    var match = $"'$(MSBuildProjectFullPath)' == '{PathPolicyMsBuild.EscapePath(buildKey.ProjectPath)}' " +
                        $"and '$(TargetFramework)' == '{PathPolicyMsBuild.EscapePath(key.TargetFramework)}'";
                    // Match the owner once per evaluation. A baseline dependency still builds,
                    // but only selected owners need a response, even when they have no request.
                    var properties = new XElement("PropertyGroup", new XAttribute("Condition", match),
                        build.IsShared
                            ? new XElement(CaptureFields.Generated, PathPolicyMsBuild.EscapePath(GeneratorOutput(buildKey)))
                            : new XElement(baselineOwner, "true"));
                    targets.Add(properties);

                    var paths = context.CompilePaths.Where(requested.ContainsKey).Select(path => requested[path]).ToArray();
                    if (paths.Length == 0)
                        continue;
                    var inputs = new PathPolicyAnalyzerInputs(new(build.Root, owner, _directory), paths);
                    var encoded = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(inputs, PathPolicyVerifier.ReportOptions));
                    properties.Add(new XElement(PathPolicyAnalyzer.RequestProperty, new XAttribute("Condition", noErrorLog), encoded),
                        new XElement("ErrorLog", new XAttribute("Condition", noErrorLog),
                            PathPolicyMsBuild.EscapePath(AnalysisLog(_directory, buildKey)) + ",version=2.1"));
                }
            }

            targets.Add(new XElement("ItemGroup",
                new XAttribute("Condition", $"'$({PathPolicyAnalyzer.RequestProperty})' != ''"),
                new XElement("CompilerVisibleProperty", new XAttribute("Include", PathPolicyAnalyzer.RequestProperty)),
                new XElement("CompilerVisibleProperty", new XAttribute("Include", "IsTestProject")),
                new XElement("Analyzer", new XAttribute("Include", PathPolicyMsBuild.EscapePath(typeof(PathPolicyAnalyzer).Assembly.Location)))));
            // Always get a new response, including for projects already built to bootstrap the validator.
            targets.Add(new XElement("ItemGroup",
                new XElement("CustomAdditionalCompileInputs", new XAttribute("Include", PathPolicyMsBuild.EscapePath(Import)))));
            const string csharp = "'$(MSBuildProjectExtension)' == '.csproj'";
            AddCaptureTarget(targets, _directory, build.IsShared, new XAttribute("AfterTargets", "CoreCompile"),
                new XAttribute("Condition", build.IsShared ? csharp : $"{csharp} and '$({baselineOwner})' == 'true'"));
            await File.WriteAllTextAsync(Import, targets.ToString(), cancellationToken);
            return owners;
        }

        /// <summary>Selects baseline roots in the original solution, or skips the build if none belong to it.</summary>
        private async Task<string?> WriteBaselineFilterAsync(string solution, IEnumerable<ProjectCaptureKey> owners,
            CancellationToken cancellationToken)
        {
            // The SDK follows ProjectReferences from the selected roots using the original solution's
            // configuration. Owners outside the solution still go through supplemental capture below.
            var entries = owners.Select(key => workspace.OwnerFor(key).EntryPath).ToHashSet(PathComparer);
            var projects = XDocument.Load(solution).Descendants("Project")
                .Select(element => (string?)element.Attribute("Path")).OfType<string>()
                .Where(path => entries.Contains(path.Replace('\\', '/'))).ToArray();
            workspace.ReportProgress?.Invoke($"merge-base solution filter selected {projects.Length} project roots");
            if (projects.Length == 0)
                return null;

            var filter = PathUtils.PathUnder(_directory, "merge-base.slnf");
            var contents = JsonSerializer.Serialize(new { solution = new { path = solution, projects } });
            await File.WriteAllTextAsync(filter, contents, cancellationToken);
            return filter;
        }

        /// <summary>Builds the restored checkout or performs a locked restore of the filtered baseline.</summary>
        private async Task BuildAsync(string solution, CancellationToken cancellationToken)
        {
            var label = build.IsShared ? "shared solution build" : "merge-base solution build";
            var stage = new SdkStage(PathPolicyStageKind.Batch, "solution", TimeSpan.FromMinutes(10), label, RepositorySolution.FileName);
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet,
                ["build", solution, "--configuration", workspace.Configuration, "-v:minimal",
                    build.IsShared ? "--no-restore" : "-p:RestoreLockedMode=true",
                    "-p:ProvideCommandLineArgs=true", "-p:EmitCompilerGeneratedFiles=true",
                    $"-p:{PathPolicyMsBuild.CaptureImportProperty}={PathPolicyMsBuild.EscapePath(Import)}"], build.Root);
            start.Environment[PathPolicyMsBuild.ValidatorProperty] = typeof(PathPolicyCompilation).Assembly.Location;
            workspace.ReportProgress?.Invoke(label);
            var elapsed = Stopwatch.StartNew();
            var output = await RunSdkAsync(workspace, stage, start, cancellationToken);
            workspace.ReportProgress?.Invoke(FormattableString.Invariant($"{label} completed in {elapsed.Elapsed.TotalSeconds:F1}s"));
            foreach (var line in output.Split('\n').Where(line => line.Contains(": warning ", StringComparison.OrdinalIgnoreCase)).Distinct())
                workspace.ReportProgress?.Invoke(PathPolicyVerifier.SafeText(line));
        }

        /// <summary>Accepts only captures with compiler arguments and reports distinct inventory paths across all owners.</summary>
        private async Task RecordCapturesAsync(IReadOnlyDictionary<ProjectCaptureKey, ProjectCaptureKey> owners,
            IReadOnlySet<ProjectCaptureKey> fixtureOwners, CancellationToken cancellationToken)
        {
            var committed = requested.ToDictionary(pair => PathUtils.PathUnder(build.Root, pair.Value.Split('/')), pair => pair.Key, PathComparer);
            // Only the live head has a complete inventory. A filtered baseline already builds from committed files.
            var builder = new PathPolicyModelBuilder(build.Root, workspace.ScratchRoot, build.IsShared ? committed : null);
            var candidates = committed.Keys.ToHashSet(PathComparer);
            var references = new Dictionary<(string, MetadataReferenceProperties), MetadataReference>();
            var solutionSources = new HashSet<string>(PathComparer);
            var accepted = 0;
            foreach (var (buildKey, key) in owners)
            {
                var file = buildKey.CaptureFile(_directory);
                if (!File.Exists(file))
                    continue; // Not built by the solution. The normal per-owner route remains mandatory.
                var capture = JsonSerializer.Deserialize<CompilerCapture>(await File.ReadAllTextAsync(file, cancellationToken))!;
                if (capture.CompilerArguments.Count == 0)
                    continue;

                var owner = workspace.OwnerFor(key);
                if (build.IsShared && !PathComparer.Equals(capture.CompilerGeneratedFilesOutputPath, GeneratorOutput(buildKey)))
                    throw new InvalidOperationException($"Compiler generator output for '{owner}' must use its isolated capture directory.");
                var analysis = await ReadAnalysisAsync(new(build.Root, owner, _directory), buildKey, cancellationToken);
                var result = await builder.BuildAsync(owner, capture, buildKey.ProjectPath, cancellationToken, references,
                    analysis is null ? null : (analysis, candidates, fixtureOwners.Contains(key)));
                if (result is AnalyzedProject hosted)
                {
                    accepted++;
                    workspace.ReportProgress?.Invoke($"compiler-hosted analyzer accepted {hosted.Report.Sources.Count} sources for {owner}");
                }

                var sources = result.CompilerSourcePaths.Where(candidates.Contains).Select(path => committed[path]).ToHashSet(PathComparer);
                workspace.RecordCapture(key, new SolutionProject(result, build.Root, sources));
                solutionSources.UnionWith(sources);
            }
            workspace.ReportProgress?.Invoke($"accepted {accepted} compiler-hosted analyzer reports");
            workspace.ReportProgress?.Invoke($"solution supplied {solutionSources.Count} distinct requested files; " +
                $"{requested.Count - solutionSources.Count} remaining for supplemental analysis");
        }
    }

    /// <summary>Maps a checkout compilation to committed inventory paths without copying coverage outputs.</summary>
    /// <param name="Capture">Verified compiler findings or the reconstructed compilation.</param>
    /// <param name="Root">The actual compiler working tree.</param>
    /// <param name="Sources">Tracked inputs mapped back to the inventory snapshot.</param>
    private sealed record SolutionProject(CapturedProject Capture, string Root, IReadOnlySet<string> Sources)
        : CapturedProject(Capture.Owner, Capture.IsTest, Sources)
    {
        /// <inheritdoc />
        internal override LoadedProjectContext? FixtureModel => Capture.FixtureModel;

        /// <inheritdoc />
        internal override PathPolicySourceContext Source(string fullPath, string relativePath, bool expanded) =>
            Capture.Source(PathUtils.PathUnder(Root, relativePath.Split('/')), relativePath, expanded);
    }

    private static string AnalysisLog(string directory, ProjectCaptureKey key) =>
        PathUtils.PathUnder(directory, key.ArtifactStem + ".sarif");

    private static async Task<PathPolicyAnalyzerReport?> ReadAnalysisAsync(PathPolicyAnalyzerRequest request,
        ProjectCaptureKey key, CancellationToken cancellationToken)
    {
        var file = AnalysisLog(request.Attempt, key);
        if (!File.Exists(file))
            return null;
        await using var stream = File.OpenRead(file);
        using var sarif = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ReadAnalyzerResult(sarif.RootElement, request);
    }

    /// <summary>Validates an isolated compiler diagnostic. Missing completion requires full local reconstruction.</summary>
    /// <remarks>Never interpret an empty diagnostics list as proof of a clean compilation.</remarks>
    internal static PathPolicyAnalyzerReport? ReadAnalyzerResult(JsonElement sarif, PathPolicyAnalyzerRequest expected)
    {
        var results = sarif.GetProperty("runs").EnumerateArray()
            .SelectMany(run => run.GetProperty("results").EnumerateArray())
            .Where(result => result.GetProperty("ruleId").GetString() == PathPolicyAnalyzer.DiagnosticId).ToArray();
        if (results.Length == 0)
            return null;
        if (results.Length != 1)
            throw new InvalidDataException($"Duplicate compiler analysis for '{expected.Owner}'.");

        var json = results[0].GetProperty("properties").GetProperty("customProperties")
            .GetProperty(PathPolicyAnalyzer.Payload).GetString();
        var report = JsonSerializer.Deserialize<PathPolicyAnalyzerReport>(json ?? "", PathPolicyVerifier.ReportOptions);
        if (report is null || report.Request != expected || report.Sources.Any(pair =>
            pair.Value is null || pair.Value.Any(finding => finding is null || finding.Owner != expected.Owner || finding.Path != pair.Key)))
            throw new InvalidDataException($"Invalid compiler analysis for '{expected.Owner}'.");
        return report;
    }
}
