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
    // Inventory and supplemental builds always live in Git snapshots. Only the head solution writes to
    // the coverage checkout. Keep fixture restores and versioned package builds away from those outputs.
    private static async Task CaptureSolutionAsync(CompilerWorkspace workspace, string root, PathPolicyProjectGraph graph,
        IReadOnlySet<ProjectCaptureKey> selected, IReadOnlyDictionary<string, string> requested, IReadOnlySet<string> fixtureOwners, CancellationToken cancellationToken)
    {
        var directory = Directory.CreateDirectory(PathUtils.PathUnder(workspace.ScratchRoot, Guid.NewGuid().ToString("N"))).FullName;
        var import = PathPolicyBatchRequest.CaptureTargets(directory);
        var targets = new XElement("Project");
        var owners = new Dictionary<ProjectCaptureKey, ProjectCaptureKey>();
        foreach (var project in graph.Projects.Values)
        {
            // A solution build cannot supply a consumer's private package feed or entry response file.
            if (PathPolicyFixtureFeed.GetPackageFamily(RelativePath(workspace.SnapshotRoot, project.ProjectPath)) is not null
                || HasResponseFile(project.ProjectPath, workspace.SnapshotRoot))
                continue;
            foreach (var context in project.Contexts)
            {
                var key = new ProjectCaptureKey(project.ProjectPath, context.TargetFramework);
                if (!selected.Contains(key))
                    continue;
                var owner = workspace.OwnerFor(key);
                var buildKey = new ProjectCaptureKey(PathUtils.PathUnder(root, owner.EntryPath.Split('/')), key.TargetFramework);
                owners.Add(buildKey, key);
                var paths = context.CompilePaths.Where(requested.ContainsKey).Select(path => requested[path]).ToArray();
                if (paths.Length == 0)
                    continue;
                var inputs = new PathPolicyAnalyzerInputs(new(root, owner, directory), paths);
                var encoded = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(inputs, PathPolicyVerifier.ReportOptions));
                var match = $"'$(MSBuildProjectFullPath)' == '{PathPolicyMsBuild.EscapePath(buildKey.ProjectPath)}' " +
                    $"and '$(TargetFramework)' == '{PathPolicyMsBuild.EscapePath(key.TargetFramework)}' and '$(ErrorLog)' == ''";
                targets.Add(new XElement("PropertyGroup", new XAttribute("Condition", match),
                    new XElement(PathPolicyAnalyzer.RequestProperty, encoded),
                    new XElement("ErrorLog", PathPolicyMsBuild.EscapePath(AnalysisLog(directory, buildKey)) + ",version=2.1")));
            }
        }

        targets.Add(new XElement("ItemGroup",
            new XAttribute("Condition", $"'$({PathPolicyAnalyzer.RequestProperty})' != ''"),
            new XElement("CompilerVisibleProperty", new XAttribute("Include", PathPolicyAnalyzer.RequestProperty)),
            new XElement("CompilerVisibleProperty", new XAttribute("Include", "IsTestProject")),
            new XElement("Analyzer", new XAttribute("Include", PathPolicyMsBuild.EscapePath(typeof(PathPolicyAnalyzer).Assembly.Location)))));
        // Always get a new response, including for projects already built to bootstrap the validator.
        targets.Add(new XElement("ItemGroup",
                new XElement("CustomAdditionalCompileInputs", new XAttribute("Include", PathPolicyMsBuild.EscapePath(import)))),
            new XElement("UsingTask", new XAttribute("TaskName", typeof(PathPolicyCaptureTask).FullName!),
                new XAttribute("AssemblyFile", PathPolicyMsBuild.ValidatorReference)),
            new XElement("Target", new XAttribute("Name", PathPolicyMsBuild.CaptureTarget),
                new XAttribute("AfterTargets", "CoreCompile"), new XAttribute("Condition", "'$(MSBuildProjectExtension)' == '.csproj'"),
                new XElement(nameof(PathPolicyCaptureTask),
                    new XAttribute(nameof(PathPolicyCaptureTask.ProjectPath), "$(MSBuildProjectFullPath)"),
                    new XAttribute(nameof(PathPolicyCaptureTask.Directory), PathPolicyMsBuild.EscapePath(directory)),
                    CaptureFields.TaskBindings())));
        await File.WriteAllTextAsync(import, targets.ToString(), cancellationToken);

        var shared = !PathComparer.Equals(root, workspace.SnapshotRoot);
        var solution = RepositorySolution.PathIn(root);
        if (!shared)
        {
            // The SDK follows ProjectReferences from the selected roots using the original solution's
            // configuration. Owners outside the solution still go through supplemental capture below.
            var entries = owners.Values.Select(key => workspace.OwnerFor(key).EntryPath).ToHashSet(PathComparer);
            var projects = XDocument.Load(solution).Descendants("Project")
                .Select(element => (string?)element.Attribute("Path")).OfType<string>()
                .Where(path => entries.Contains(path.Replace('\\', '/'))).ToArray();
            workspace.ReportProgress?.Invoke($"merge-base solution filter selected {projects.Length} project roots");
            if (projects.Length == 0)
                return;

            var filter = PathUtils.PathUnder(directory, "merge-base.slnf");
            var contents = JsonSerializer.Serialize(new { solution = new { path = solution, projects } });
            await File.WriteAllTextAsync(filter, contents, cancellationToken);
            solution = filter;
        }
        var label = shared ? "shared solution build" : "merge-base solution build";
        var stage = new SdkStage(PathPolicyStageKind.Batch, "solution", TimeSpan.FromMinutes(10), label, RepositorySolution.FileName);
        var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet,
            ["build", solution, "--configuration", workspace.Configuration, "-v:minimal",
                shared ? "--no-restore" : "-p:RestoreLockedMode=true",
                "-p:ProvideCommandLineArgs=true", "-p:EmitCompilerGeneratedFiles=true",
                $"-p:{PathPolicyMsBuild.CaptureImportProperty}={PathPolicyMsBuild.EscapePath(import)}"], root);
        start.Environment[PathPolicyMsBuild.ValidatorProperty] = typeof(PathPolicyCompilation).Assembly.Location;
        workspace.ReportProgress?.Invoke(label);
        var elapsed = Stopwatch.StartNew();
        var output = await RunSdkAsync(workspace, stage, start, cancellationToken);
        workspace.ReportProgress?.Invoke(FormattableString.Invariant($"{label} completed in {elapsed.Elapsed.TotalSeconds:F1}s"));
        foreach (var line in output.Split('\n').Where(line => line.Contains(": warning ", StringComparison.OrdinalIgnoreCase)).Distinct())
            workspace.ReportProgress?.Invoke(PathPolicyVerifier.SafeText(line));

        var builder = new PathPolicyModelBuilder(root, workspace.ScratchRoot);
        var candidates = requested.Values.Select(path => PathUtils.PathUnder(root, path.Split('/'))).ToHashSet(PathComparer);
        var references = new Dictionary<(string, MetadataReferenceProperties), MetadataReference>();
        var solutionSources = new HashSet<string>(PathComparer);
        var accepted = 0;
        foreach (var (buildKey, key) in owners)
        {
            var file = CaptureFile(directory, buildKey.ProjectPath, key.TargetFramework);
            if (!File.Exists(file))
                continue; // Not built by the solution. The normal per-owner route remains mandatory.
            var capture = JsonSerializer.Deserialize<CompilerCapture>(await File.ReadAllTextAsync(file, cancellationToken))!;
            if (capture.CompilerArguments.Count == 0)
                continue;

            var owner = workspace.OwnerFor(key);
            var analysis = await ReadAnalysisAsync(new(root, owner, directory), buildKey, cancellationToken);
            var result = await builder.BuildAsync(owner, capture, buildKey.ProjectPath, cancellationToken, references,
                analysis is null ? null : (analysis, candidates));
            var model = result as LoadedProjectContext;
            if (result is AnalyzedProject hosted)
            {
                accepted++;
                workspace.ReportProgress?.Invoke($"compiler-hosted analyzer accepted {hosted.Report.Sources.Count} sources for {owner}");
                // Staged fixtures need their owner's symbols in addition to its completed source analysis.
                if (fixtureOwners.Contains(key.ProjectPath))
                    model = (LoadedProjectContext)await builder.BuildAsync(owner, capture, buildKey.ProjectPath, cancellationToken, references);
            }

            var sources = result.CompilerSourcePaths.Where(candidates.Contains)
                .Select(path => PathUtils.PathUnder(workspace.SnapshotRoot, RelativePath(root, path).Split('/'))).ToHashSet(PathComparer);
            workspace.RecordCapture(key, new SolutionProject(result, root, sources, model));
            solutionSources.UnionWith(sources);
        }
        workspace.ReportProgress?.Invoke($"accepted {accepted} compiler-hosted analyzer reports");
        workspace.ReportProgress?.Invoke($"solution supplied {solutionSources.Count} distinct requested files; " +
            $"{requested.Count - solutionSources.Count} remaining for supplemental analysis");
    }

    private static bool HasResponseFile(string project, string root)
    {
        var directory = Path.GetDirectoryName(project)!;
        if (File.Exists(PathUtils.PathUnder(directory, PathPolicyBuildSettings.ProjectResponseFile)))
            return true;
        while (true)
        {
            if (File.Exists(PathUtils.PathUnder(directory, PathPolicyBuildSettings.DirectoryResponseFile)))
                return true;
            if (PathComparer.Equals(directory, root))
                return false;
            directory = Path.GetDirectoryName(directory)!;
        }
    }

    /// <summary>Maps a checkout compilation to committed inventory paths without copying coverage outputs.</summary>
    /// <param name="Capture">Verified compiler findings or the reconstructed compilation.</param>
    /// <param name="Root">The actual compiler working tree.</param>
    /// <param name="Sources">Tracked inputs mapped back to the inventory snapshot.</param>
    /// <param name="Model">Required only to bind separately staged fixtures or reconstruct missing diagnostics.</param>
    private sealed record SolutionProject(CapturedProject Capture, string Root, IReadOnlySet<string> Sources,
        LoadedProjectContext? Model) : CapturedProject(Capture.Owner, Capture.IsTest, Sources)
    {
        /// <inheritdoc />
        internal override PathPolicySourceContext Source(string fullPath, string relativePath, bool expanded) =>
            Capture.Source(PathUtils.PathUnder(Root, relativePath.Split('/')), relativePath, expanded);
    }

    private static string AnalysisLog(string directory, ProjectCaptureKey key) =>
        PathUtils.PathUnder(directory, Hash(key.ProjectPath + "|" + key.TargetFramework) + ".sarif");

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
