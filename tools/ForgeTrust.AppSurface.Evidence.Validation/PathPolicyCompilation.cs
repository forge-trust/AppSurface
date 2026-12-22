using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyCompilerPaths;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyProjectGraph;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Classifies compiler SDK invocations independently of diagnostic filenames.</summary>
internal enum PathPolicyStageKind
{
    /// <summary>Shared project or file-based item evaluation.</summary>
    Inventory,
    /// <summary>One discovery or framework query for a project with an automatic response file.</summary>
    ResponseFileInventory,
    /// <summary>Restore performed separately to determine build order.</summary>
    Restore,
    /// <summary>One traversal, including a traversal interrupted for replanning.</summary>
    Batch,
    /// <summary>Initial compiler capture for a single project or file-based entry.</summary>
    Individual,
    /// <summary>Recapture after an incremental build omitted compiler arguments.</summary>
    ForcedCapture,
}

/// <summary>Controls source selection and compiler capture for a single snapshot and configuration.</summary>
/// <param name="ExpandOwners">Project or file-based entry paths whose full authored source sets are required. Defaults to none.</param>
/// <param name="LateSourceCandidates">Sources eligible for nearest-project discovery. Null includes all requested paths, an empty set disables it.</param>
/// <param name="Configuration">Build configuration for evaluation and capture. Defaults to Release.</param>
/// <param name="ProjectSettings">Snapshot-specific Docs overlays and verified Config compatibility package inputs.</param>
/// <param name="ReportProgress">Optional synchronous observer for phase changes and the number of distinct
/// project contexts captured in this configuration, including batch and individual builds.</param>
/// <param name="RecordStage">Optional per-load observer called once per observed SDK process exit, including failures.
/// Use a separate nonthrowing observer per concurrent load. No exit is reported when startup fails.</param>
internal sealed record PathPolicyCompilationOptions(
    IReadOnlyCollection<string>? ExpandOwners = null,
    IReadOnlyCollection<string>? LateSourceCandidates = null,
    string Configuration = "Release",
    PathPolicyProjectSettings? ProjectSettings = null,
    Action<string>? ReportProgress = null,
    Action<PathPolicyStageKind>? RecordStage = null)
{
    /// <summary>Limits captures to one owner partition after global discovery. Null captures all owners.</summary>
    internal string? Shard { get; init; }

    /// <summary>Record conditional owner selection for a base scan that runs before the head findings are available.</summary>
    internal bool DeferBaseSelection { get; init; }

    /// <summary>Isolates cold Tailwind runtime downloads per distributed snapshot without overriding explicit caches.</summary>
    /// <param name="environment">Child environment for one SDK invocation.</param>
    /// <param name="scratch">Absolute scratch directory scoped to one revision and configuration.</param>
    internal void ConfigureDownloads(IDictionary<string, string?> environment, string scratch)
    {
        if (Shard is not null)
            environment.TryAdd("TailwindDownloadCacheRoot", PathUtils.PathUnder(scratch, "tailwind"));
    }
}

/// <summary>Loads semantic models from the SDK-evaluated compiler inputs for one isolated repository snapshot.</summary>
internal static partial class PathPolicyCompilation
{
    private static readonly TimeSpan EvaluationTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CompilationTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Loads contexts for requested sources and every source owned by an explicitly expanded project or script.</summary>
    /// <param name="snapshotRoot">The root of an isolated Git tree.</param>
    /// <param name="sourcePaths">Normalized repository-relative C# candidate paths.</param>
    /// <param name="dotnet">The pinned .NET SDK executable.</param>
    /// <param name="scratch">Run-owned scratch for compiler outputs and bounded process logs.</param>
    /// <param name="cancellationToken">Cancels evaluation, restore and compiler-context acquisition.</param>
    /// <param name="options">Selection, build and observation settings. Omit for the <see cref="PathPolicyCompilationOptions"/> defaults.</param>
    /// <returns>One context per discovered source and compiler owner, ordered by source and owner.</returns>
    /// <remarks>The verifier determines which candidates must have an owner.</remarks>
    internal static async Task<IReadOnlyList<PathPolicySourceContext>> LoadAsync(string snapshotRoot,
        IReadOnlyCollection<string> sourcePaths, string dotnet, string scratch, CancellationToken cancellationToken,
        PathPolicyCompilationOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotRoot);
        ArgumentNullException.ThrowIfNull(sourcePaths);
        ArgumentException.ThrowIfNullOrWhiteSpace(dotnet);
        ArgumentException.ThrowIfNullOrWhiteSpace(scratch);
        cancellationToken.ThrowIfCancellationRequested();

        snapshotRoot = Path.GetFullPath(snapshotRoot);
        scratch = Path.GetFullPath(scratch);
        if (!Directory.Exists(snapshotRoot))
            throw new DirectoryNotFoundException($"Compiler snapshot root does not exist: '{snapshotRoot}'.");

        options ??= new();
        var workspace = new CompilerWorkspace(snapshotRoot, dotnet, scratch, options);
        Directory.CreateDirectory(workspace.LogDirectory);

        var requested = NormalizePaths(snapshotRoot, sourcePaths, "source");
        var expanded = NormalizePaths(snapshotRoot, options.ExpandOwners ?? [], "owner");
        foreach (var path in requested)
        {
            if (!path.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Path-policy source must be a C# file: '{path.RelativePath}'.", nameof(sourcePaths));
            if (!File.Exists(path.FullPath))
                throw new FileNotFoundException($"Requested compiler source is absent from this snapshot: '{path.RelativePath}'.", path.FullPath);
        }

        var expandedProjectPaths = expanded
            .Where(path => path.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && File.Exists(path.FullPath))
            .Select(path => path.FullPath)
            .ToHashSet(PathComparer);
        var projectPaths = requested.Length > 0 || expandedProjectPaths.Count > 0
            ? EnumerateFiles(snapshotRoot, "*.csproj").ToArray()
            : [];
        options.ReportProgress?.Invoke($"evaluating {projectPaths.Length} projects");
        var graph = await EvaluateProjectsAsync(workspace, projectPaths, cancellationToken)
            .ConfigureAwait(false);

        var requestedByFullPath = requested.ToDictionary(path => path.FullPath, path => path.RelativePath, PathComparer);
        var lateSources = options.LateSourceCandidates is null ? requested
            : NormalizePaths(snapshotRoot, options.LateSourceCandidates, "late source candidate");
        graph.ExpandConsumers(expandedProjectPaths, cancellationToken);
        var projectSelections = SelectProjectContexts(graph.Projects.Values, requestedByFullPath, expandedProjectPaths);
        var unclaimed = lateSources.Select(path => path.FullPath).ToHashSet(PathComparer);
        foreach (var context in graph.Projects.Values.SelectMany(project => project.Contexts))
        {
            unclaimed.ExceptWith(context.CompilePaths);
            unclaimed.ExceptWith(context.StagedSources.Select(source => source.Path));
        }

        var expandedSourcePaths = expanded
            .Where(path => path.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(path => path.FullPath)
            .ToHashSet(PathComparer);
        var scriptCandidates = requested.Length == 0 && expandedProjectPaths.Count == 0
            ? expandedSourcePaths.Where(path => File.Exists(path) && HasLeadingFileBasedDirective(path))
                .OrderBy(path => path, PathComparer).ToArray()
            : EnumerateFileBasedEntries(snapshotRoot, cancellationToken);
        var expandedScriptPaths = scriptCandidates.Where(expandedSourcePaths.Contains).ToHashSet(PathComparer);
        var snapshotSources = expandedProjectPaths.Count > 0 || expandedScriptPaths.Count > 0
            ? EnumerateCSharpSources(snapshotRoot).ToHashSet(PathComparer)
            : new HashSet<string>(PathComparer);
        var scriptSelections = new Dictionary<string, string[]>(PathComparer);
        options.ReportProgress?.Invoke($"evaluating {scriptCandidates.Length} file-based entries");
        foreach (var scriptPath in scriptCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evaluation = await EvaluateScriptAsync(workspace, scriptPath, cancellationToken)
                .ConfigureAwait(false);
            unclaimed.ExceptWith(evaluation.CompilePaths);
            if (evaluation.ProjectReferences.Any(expandedProjectPaths.Contains))
                expandedScriptPaths.Add(scriptPath);
            if (expandedScriptPaths.Contains(scriptPath) || evaluation.CompilePaths.Any(requestedByFullPath.ContainsKey))
                scriptSelections.Add(scriptPath, evaluation.CompilePaths);
        }

        var fixtures = ExplicitFixtureMappings(snapshotRoot);
        // The declared owner supplies references for staged programs, even when a different
        // project is closer to the file. Order its capture before nested builds too.
        var stagedOwners = graph.Projects.Values.SelectMany(project => project.Contexts
            .Where(context => context.StagedSources.Any(source => requestedByFullPath.ContainsKey(source.Path)))
            .Select(context => new ProjectCaptureKey(project.ProjectPath, context.TargetFramework)));
        // Selection and consumer expansion need the complete graph, including linked sources in other partitions.
        projectSelections = projectSelections.Where(item => workspace.Includes(item.Key.ProjectPath)).ToArray();
        if (options.Shard is not null)
        {
            // Staged programs add trees to an existing compilation, so keep their real owner models.
            var fixtureOwners = fixtures.Values.ToHashSet(PathComparer);
            fixtureOwners.UnionWith(graph.Projects.Values.Where(project =>
                project.Contexts.Any(context => context.StagedSources.Length > 0)).Select(project => project.ProjectPath));
            workspace.Candidates.UnionWith(requestedByFullPath.Keys);
            workspace.Candidates.UnionWith(snapshotSources);
            foreach (var selection in projectSelections.Where(item => !fixtureOwners.Contains(item.Key.ProjectPath)))
            {
                // Use the same selection as the final scan. A new compiler input after evaluation or
                // a spelling different from Git requires reconstruction with the actual compiler inputs.
                var selected = SelectCompilerSources(selection.CompilePaths, requestedByFullPath, snapshotRoot,
                    snapshotSources, selection.IsExpanded);
                workspace.AnalyzerPaths.Add(selection.Key, selected.Select(input => input.RelativePath).ToArray());
            }
        }
        var selectedScripts = scriptSelections.Keys.Where(workspace.Includes).OrderBy(path => path, PathComparer).ToArray();
        var selectedKeys = projectSelections.Select(item => item.Key).ToArray();
        var fallbackKeys = FallbackCaptureKeys(graph, fixtures, requestedByFullPath, unclaimed).Concat(stagedOwners)
            .Where(key => workspace.Includes(key.ProjectPath));
        options.ReportProgress?.Invoke($"capturing {selectedKeys.Length} selected project contexts and {selectedScripts.Length} file-based entries");
        await CaptureProjectsAsync(workspace, selectedKeys, fallbackKeys, graph, cancellationToken).ConfigureAwait(false);

        var result = new Dictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext>();
        foreach (var selection in projectSelections.OrderBy(item => workspace.OwnerFor(item.Key).ToString(), StringComparer.Ordinal))
        {
            var loaded = await workspace.GetOrLoadAsync(selection.Key, cancellationToken).ConfigureAwait(false);
            var selected = SelectCompilerSources(loaded.CompilerSourcePaths, requestedByFullPath, snapshotRoot, snapshotSources, selection.IsExpanded);
            AddOwnedContexts(selected, loaded, result, selection.IsExpanded,
                lateBinding: LateBinding(selection.CompilePaths, selection.Key.ProjectPath));
        }

        foreach (var scriptPath in selectedScripts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isExpanded = expandedScriptPaths.Contains(scriptPath);
            var loaded = await LoadScriptContextAsync(workspace, scriptPath, cancellationToken)
                .ConfigureAwait(false);
            var selected = SelectCompilerSources(loaded.CompilerSourcePaths, requestedByFullPath, snapshotRoot, snapshotSources, isExpanded);
            AddOwnedContexts(selected, loaded, result, isExpanded, lateBinding: LateBinding(scriptSelections[scriptPath], null));
        }

        // A target can add a compiler input after evaluation. A full base capture sees it even when
        // the eventual requested paths would not select this owner. Keep only the evaluated triggers
        // for such inputs. Staged, explicit and ordinary evaluated sources select themselves.
        Func<string, PathPolicyLateBinding?>? LateBinding(string[] compilePaths, string? project)
        {
            if (!options.DeferBaseSelection)
                return null;
            var evaluated = compilePaths.ToHashSet(PathComparer);
            var triggers = evaluated.Where(requestedByFullPath.ContainsKey)
                .Select(path => requestedByFullPath[path]).Order(StringComparer.Ordinal).ToArray();
            return path => evaluated.Contains(path) ? null : new(triggers, project is not null &&
                NearestProjects(graph.Projects.Values, path).Any(owner => PathComparer.Equals(owner.ProjectPath, project)));
        }

        options.ReportProgress?.Invoke("checking fixture and fallback source ownership");
        await AddExplicitFixtureContextsAsync(workspace, fixtures, requestedByFullPath, graph.Projects, expandedProjectPaths,
            result, cancellationToken)
            .ConfigureAwait(false);
        await AddNearestProjectFallbackContextsAsync(workspace, lateSources, graph.Projects, result, cancellationToken)
            .ConfigureAwait(false);

        return result.Values
            .OrderBy(context => context.Path, StringComparer.Ordinal)
            .ThenBy(context => context.Owner.ToString(), StringComparer.Ordinal)
            .ToArray();
    }

    private static NormalizedPath[] NormalizePaths(string snapshotRoot, IReadOnlyCollection<string> paths, string role)
    {
        var normalized = new Dictionary<string, NormalizedPath>(StringComparer.Ordinal);
        foreach (var input in paths)
        {
            if (string.IsNullOrWhiteSpace(input))
                throw new ArgumentException($"A {role} path cannot be empty.", nameof(paths));

            var relative = input.Replace('\\', '/');
            var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (relative.StartsWith('/') || segments.Any(segment => segment is "." or ".."))
                throw new ArgumentException($"The {role} path is not normalized and repository-relative: '{input}'.", nameof(paths));

            var fullPath = PathUtils.PathUnder(snapshotRoot, segments);
            normalized.TryAdd(string.Join('/', segments), new(string.Join('/', segments), fullPath));
        }

        return normalized.Values.OrderBy(path => path.RelativePath, StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> EnumerateFiles(string root, string pattern)
    {
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.Count > 0)
        {
            var current = directories.Pop();
            foreach (var file in Directory.EnumerateFiles(current, pattern, SearchOption.TopDirectoryOnly)
                         .OrderBy(path => path, PathComparer))
                yield return file;

            foreach (var directory in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly)
                         .Where(path => !IsGeneratedDirectory(Path.GetFileName(path)))
                         .OrderByDescending(path => path, PathComparer))
                directories.Push(directory);
        }
    }

    // Match the verifier's extension rule on case-sensitive filesystems as well.
    private static IEnumerable<string> EnumerateCSharpSources(string root) =>
        EnumerateFiles(root, "*").Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));

    /// <summary>Filters compiler inputs by the snapshot's source and generated-directory rules.</summary>
    internal static bool IsAuthoredSource(string relativePath) =>
        relativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !relativePath.Split('/').Any(IsGeneratedDirectory);

    private static bool IsGeneratedDirectory(string name)
        => name is ".git" or "bin" or "obj" or "node_modules" or "artifacts" or "TestResults";

    private static async Task<PathPolicyProjectGraph> EvaluateProjectsAsync(CompilerWorkspace workspace,
        IReadOnlyCollection<string> projectPaths, CancellationToken cancellationToken)
    {
        var shared = new List<string>();
        var inventories = new List<ProjectInventory>(projectPaths.Count);
        var directoryResponses = new Dictionary<string, bool>(PathComparer);
        foreach (var project in projectPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.GetDirectoryName(project)!;
            if (HasDirectoryResponseFile(directory)
                || File.Exists(PathUtils.PathUnder(directory, PathPolicyBuildSettings.ProjectResponseFile)))
                inventories.Add(await EvaluateResponseFileProjectAsync(workspace, project, cancellationToken).ConfigureAwait(false));
            else
                shared.Add(project);
        }

        if (shared.Count > 0)
            inventories.AddRange(await EvaluateSharedProjectsAsync(workspace, shared, cancellationToken).ConfigureAwait(false));
        return new PathPolicyProjectGraph(inventories);

        // The SDK searches beyond the snapshot. Probe each shared ancestor once per inventory.
        bool HasDirectoryResponseFile(string? directory)
        {
            if (directory is null)
                return false;
            if (!directoryResponses.TryGetValue(directory, out var found))
            {
                found = File.Exists(PathUtils.PathUnder(directory, PathPolicyBuildSettings.DirectoryResponseFile))
                    || HasDirectoryResponseFile(Path.GetDirectoryName(directory));
                directoryResponses.Add(directory, found);
            }
            return found;
        }
    }

    // Automatic response files belong to the command-line entry project. Neither loading
    // it in a ProjectCollection nor building it beneath a traversal driver reads those switches.
    private static async Task<ProjectInventory> EvaluateResponseFileProjectAsync(CompilerWorkspace workspace,
        string project, CancellationToken cancellationToken)
    {
        var relative = RelativePath(workspace.SnapshotRoot, project);
        var settings = workspace.ProjectSettings.InventorySettings(project, relative, workspace.Configuration);
        var (initial, targets) = await QueryAsync(settings).ConfigureAwait(false);
        var (frameworks, singleTarget) = ProjectInventory.SelectFrameworks(initial.TargetFramework, targets);
        var contexts = new List<ProjectEvaluationContext>();
        foreach (var framework in frameworks)
        {
            var (effective, _) = await QueryAsync(settings with { TargetFramework = framework }).ConfigureAwait(false);
            contexts.Add(effective.ReconcileReferences(initial.ProjectReferences, singleTarget));
        }
        return new(project, CanBatch: false, contexts) { MayWriteReferences = true };

        async Task<(ProjectEvaluationContext Context, string Targets)> QueryAsync(PathPolicyBuildSettings build)
        {
            var stage = new SdkStage(PathPolicyStageKind.ResponseFileInventory, StageName("items", relative + "|" + build.TargetFramework),
                EvaluationTimeout, "MSBuild item evaluation", relative);
            var output = PathUtils.PathUnder(workspace.ScratchRoot, Guid.NewGuid().ToString("N") + ".json");
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, build.InventoryArguments(project, output), workspace.SnapshotRoot);
            await RunSdkAsync(workspace, stage, start, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(output, cancellationToken).ConfigureAwait(false));
            var properties = document.RootElement.GetProperty("Properties");
            return (ReadEvaluationContext(document.RootElement), ReadProperty(properties, "TargetFrameworks"));
        }
    }

    private static async Task<ProjectInventory[]> EvaluateSharedProjectsAsync(CompilerWorkspace workspace,
        IReadOnlyCollection<string> projectPaths, CancellationToken cancellationToken)
    {
        // Keep project paths out of the MSBuild command line and item syntax. The task
        // shares imports across ordinary projects without running their build targets.
        var stage = new SdkStage(PathPolicyStageKind.Inventory, StageName("items", Guid.NewGuid().ToString("N")),
            EvaluationTimeout, "MSBuild item evaluation", workspace.Configuration);
        var driver = PathUtils.PathUnder(workspace.ScratchRoot, stage.Name + ".proj");
        var inputs = PathUtils.PathUnder(workspace.ScratchRoot, stage.Name + ".json");
        var output = PathUtils.PathUnder(workspace.ScratchRoot, stage.Name + ".result.json");
        // MSBuildThisFileDirectory can decode a literal percent sequence in the scratch root.
        var inputAttribute = new XAttribute(nameof(PathPolicyInventoryTask.Input), PathPolicyMsBuild.EscapePath(inputs));
        var outputAttribute = new XAttribute(nameof(PathPolicyInventoryTask.Output), PathPolicyMsBuild.EscapePath(output));
        await File.WriteAllTextAsync(driver, $"""
            <Project>
              <UsingTask TaskName="{typeof(PathPolicyInventoryTask).FullName}"
                         AssemblyFile="{PathPolicyMsBuild.ValidatorReference}" />
              <Target Name="Inventory">
                <{nameof(PathPolicyInventoryTask)} {inputAttribute} {outputAttribute} />
              </Target>
            </Project>
            """, cancellationToken);
        var request = new PathPolicyInventoryRequest(workspace.SnapshotRoot, workspace.Configuration, projectPaths,
            workspace.ProjectSettings.DocsOverlayPath);
        await File.WriteAllTextAsync(inputs, JsonSerializer.Serialize(request), cancellationToken);
        var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet,
            ["msbuild", driver, "-nologo", "-verbosity:quiet", "-target:Inventory"], workspace.SnapshotRoot);
        start.Environment[PathPolicyMsBuild.ValidatorProperty] = typeof(PathPolicyCompilation).Assembly.Location;
        await RunSdkAsync(workspace, stage, start, cancellationToken).ConfigureAwait(false);
        var inventories = JsonSerializer.Deserialize<ProjectInventory[]>(
            await File.ReadAllTextAsync(output, cancellationToken))!;
        if (!projectPaths.SequenceEqual(inventories.Select(item => item.ProjectPath), PathComparer))
            throw new InvalidOperationException("MSBuild returned an incomplete path-policy project inventory.");

        return inventories;
    }

    private static async Task<CapturedProject> LoadProjectContextAsync(CompilerWorkspace workspace, ProjectCaptureKey key,
        CancellationToken cancellationToken)
    {
        var owner = workspace.OwnerFor(key);
        var relativeProject = owner.EntryPath;
        var ownerLabel = owner.ToString();
        var stage = new SdkStage(PathPolicyStageKind.Individual, StageName("compile", ownerLabel), CompilationTimeout,
            "SDK compiler-context acquisition", ownerLabel);
        // The snapshot already owns its bin and obj directories. Keeping the repository layout
        // lets imported tasks resolve sibling outputs through their normal paths.
        var settings = PathPolicyBuildSettings.ForCapture(key.ProjectPath, relativeProject, workspace.Configuration,
            key.TargetFramework, workspace.ProjectSettings.DocsOverlayPath);
        var arguments = settings.CaptureArguments(key.ProjectPath);
        await workspace.AddFixtureArgumentsAsync(relativeProject, arguments, cancellationToken).ConfigureAwait(false);

        var output = await CaptureCompilerArgumentsAsync(workspace, stage, arguments, workspace.SnapshotRoot, cancellationToken)
            .ConfigureAwait(false);
        return await workspace.Models.BuildAsync(owner, output, key.ProjectPath, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<CapturedProject> LoadScriptContextAsync(CompilerWorkspace workspace, string scriptPath,
        CancellationToken cancellationToken)
    {
        var scriptRelative = RelativePath(workspace.SnapshotRoot, scriptPath);
        var artifacts = PathUtils.PathUnder(workspace.ScratchRoot, "path-policy-artifacts", Hash("script|" + scriptRelative));
        var stage = new SdkStage(PathPolicyStageKind.Individual, StageName("script", scriptRelative), CompilationTimeout,
            "File-based compiler-context acquisition", scriptRelative);
        var settings = PathPolicyBuildSettings.ForCapture(scriptPath, scriptRelative, workspace.Configuration);
        var arguments = settings.CaptureArguments(scriptPath);
        arguments.AddRange(["--artifacts-path", artifacts]);

        // File-based builds resolve MSBuild result filenames beside the entry file.
        var output = await CaptureCompilerArgumentsAsync(workspace, stage, arguments, Path.GetDirectoryName(scriptPath)!, cancellationToken)
            .ConfigureAwait(false);
        var owner = CreateOwner(scriptRelative, output.TargetFramework, workspace.Configuration);
        return await workspace.Models.BuildAsync(owner, output, scriptPath, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Reads each build's compiler query from a fresh file so restore warnings remain in the SDK log.</summary>
    /// <remarks>MSBuild resolves the result name in <paramref name="resultDirectory"/> inside the isolated snapshot.
    /// Pass only a filename because dotnet build can strip quotes around paths containing commas or semicolons.</remarks>
    private static async Task<CompilerCapture> CaptureCompilerArgumentsAsync(CompilerWorkspace workspace,
        SdkStage stage, List<string> arguments, string resultDirectory, CancellationToken cancellationToken)
    {
        arguments.AddRange(CaptureFields.Query);
        var output = await BuildAsync(stage).ConfigureAwait(false);
        if (output.CompilerArguments.Count > 0)
            return output;

        // A prior build can let CoreCompile run incrementally without returning any arguments.
        // Force it to execute while retaining normal SDK targets and project-reference resolution.
        workspace.ReportProgress?.Invoke("retrying compiler capture with incremental outputs disabled");
        var forceOutput = PathUtils.PathUnder(workspace.ScratchRoot, stage.Name + ".missing");
        arguments.Add("-p:NonExistentFile=" + PathPolicyMsBuild.EscapePath(forceOutput));
        return await BuildAsync(stage with
        {
            Kind = PathPolicyStageKind.ForcedCapture,
            Name = stage.Name + "-capture",
            Operation = stage.Operation + " (forced capture)",
        }).ConfigureAwait(false);

        async Task<CompilerCapture> BuildAsync(SdkStage attempt)
        {
            var resultName = $".path-policy-{Guid.NewGuid():N}.json";
            var resultPath = PathUtils.PathUnder(resultDirectory, resultName);
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
            start.ArgumentList.Add("-getResultOutputFile:" + resultName);
            try
            {
                await RunSdkAsync(workspace, attempt, start, cancellationToken).ConfigureAwait(false);
                return ParseCompilerCapture(await File.ReadAllTextAsync(resultPath, cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                File.Delete(resultPath);
            }
        }
    }

    private static async Task<ProjectEvaluationContext> EvaluateScriptAsync(CompilerWorkspace workspace, string scriptPath,
        CancellationToken cancellationToken)
    {
        var scriptRelative = RelativePath(workspace.SnapshotRoot, scriptPath);
        var artifacts = PathUtils.PathUnder(workspace.ScratchRoot, "path-policy-artifacts", Hash("script|" + scriptRelative));
        var stage = new SdkStage(PathPolicyStageKind.Inventory, StageName("script-items", scriptRelative), EvaluationTimeout,
            "File-based SDK item evaluation", scriptRelative);
        var settings = PathPolicyBuildSettings.ForEvaluation(scriptRelative, workspace.Configuration);
        var arguments = settings.EvaluationArguments(scriptPath);
        arguments.AddRange(["--artifacts-path", artifacts, "-getItem:Compile,ProjectReference", "-getProperty:TargetFramework"]);

        var json = await RunSdkQueryAsync(workspace, stage, arguments, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        return ReadEvaluationContext(document.RootElement);
    }

    private static ProjectEvaluationContext ReadEvaluationContext(JsonElement root)
    {
        var items = root.GetProperty("Items");
        return new(ReadProperty(root.GetProperty("Properties"), "TargetFramework"),
            ReadItemPaths(items.GetProperty("Compile")), ReadItemPaths(items.GetProperty("ProjectReference")))
        {
            StagedSources = items.TryGetProperty(StagedFixtureSource.ItemName, out var sources)
                ? sources.EnumerateArray().Select(item => new StagedFixtureSource(
                    Path.GetFullPath(item.GetProperty("FullPath").GetString()!),
                    item.TryGetProperty("AssemblyName", out var name) ? name.GetString() : null)).ToArray()
                : [],
        };
    }

    private static void AddOwnedContexts(IEnumerable<(string FullPath, string RelativePath)> selectedSources, CapturedProject loaded,
        IDictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext> result, bool expandedOwner = false,
        bool fallback = false, Func<string, PathPolicyLateBinding?>? lateBinding = null)
    {
        foreach (var (fullPath, relativePath) in selectedSources.OrderBy(source => source.FullPath, PathComparer))
        {
            // A conditional primary already represents this same compiler context if it becomes a fallback.
            if (fallback && result.ContainsKey((relativePath, loaded.Owner)))
                continue;
            result[(relativePath, loaded.Owner)] = loaded.Source(fullPath, relativePath, expandedOwner) with
            {
                Fallback = fallback,
                LateBinding = lateBinding?.Invoke(fullPath),
            };
        }
    }

    /// <summary>Includes potential late-source and fixture owners in build ordering without expanding their source sets.</summary>
    private static IEnumerable<ProjectCaptureKey> FallbackCaptureKeys(PathPolicyProjectGraph graph,
        IReadOnlyDictionary<string, string> fixtures, IReadOnlyDictionary<string, string> requested, IReadOnlySet<string> unclaimed)
    {
        var fallback = fixtures.Where(pair => requested.ContainsKey(pair.Key)).Select(pair => pair.Value).ToHashSet(PathComparer);
        foreach (var path in unclaimed.Where(path => !fixtures.ContainsKey(path)))
            fallback.UnionWith(NearestProjects(graph.Projects.Values, path).Select(project => project.ProjectPath));

        return graph.Projects.Values.Where(project => fallback.Contains(project.ProjectPath))
            .SelectMany(project => project.Contexts.Select(context => new ProjectCaptureKey(project.ProjectPath, context.TargetFramework)));
    }

    private static IEnumerable<ProjectInventory> NearestProjects(IEnumerable<ProjectInventory> inventories, string fullPath)
    {
        var nearest = inventories.Where(inventory => inventory.Contexts.Count > 0)
            .GroupBy(inventory => Path.GetDirectoryName(inventory.ProjectPath)!, PathComparer)
            .Where(group => IsContainedBy(group.Key, fullPath))
            .MaxBy(group => group.Key.Length);
        return nearest?.AsEnumerable() ?? [];
    }

    private static async Task AddNearestProjectFallbackContextsAsync(CompilerWorkspace workspace,
        IReadOnlyList<NormalizedPath> lateSources, IReadOnlyDictionary<string, ProjectInventory> inventories,
        IDictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext> result,
        CancellationToken cancellationToken)
    {
        var coveredPaths = result.Values.Where(source => source.LateBinding is null).Select(source => source.Path).ToHashSet(StringComparer.Ordinal);
        var fallbackProjects = new Dictionary<string, (ProjectInventory Inventory, HashSet<string> Paths)>(PathComparer);
        foreach (var (relativePath, fullPath) in lateSources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (coveredPaths.Contains(relativePath))
                continue;

            foreach (var inventory in NearestProjects(inventories.Values, fullPath))
            {
                if (!workspace.Includes(inventory.ProjectPath))
                    continue;
                if (!fallbackProjects.TryGetValue(inventory.ProjectPath, out var fallback))
                {
                    fallback = (inventory, new HashSet<string>(PathComparer));
                    fallbackProjects.Add(inventory.ProjectPath, fallback);
                }
                fallback.Paths.Add(fullPath);
            }
        }

        foreach (var fallback in fallbackProjects.Values.OrderBy(item => item.Inventory.ProjectPath, PathComparer))
        {
            foreach (var context in fallback.Inventory.Contexts.OrderBy(item => item.TargetFramework, StringComparer.Ordinal))
            {
                var loaded = await workspace.GetOrLoadAsync(new(fallback.Inventory.ProjectPath, context.TargetFramework), cancellationToken)
                    .ConfigureAwait(false);
                var selected = fallback.Paths.Where(loaded.CompilerSourcePaths.Contains)
                    .Select(path => (path, RelativePath(workspace.SnapshotRoot, path)));
                AddOwnedContexts(selected, loaded, result, fallback: true);
            }
        }
    }

    // Both SDK entry kinds use the captured compiler inputs. A requested path
    // retains its repository spelling, and expansion adds authored sources only.
    private static IEnumerable<(string FullPath, string RelativePath)> SelectCompilerSources(IEnumerable<string> compilerSourcePaths,
        IReadOnlyDictionary<string, string> requestedByFullPath, string snapshotRoot, IReadOnlySet<string> snapshotSources, bool isExpanded)
    {
        foreach (var path in compilerSourcePaths)
        {
            if (requestedByFullPath.TryGetValue(path, out var relativePath))
                yield return (path, relativePath);
            else if (isExpanded && snapshotSources.Contains(path))
                yield return (path, RelativePath(snapshotRoot, path));
        }
    }

    private static IReadOnlyDictionary<string, string> ExplicitFixtureMappings(string snapshotRoot)
    {
        var validationProject = PathUtils.PathUnder(snapshotRoot, "tools", "ForgeTrust.AppSurface.Evidence.Validation",
            "ForgeTrust.AppSurface.Evidence.Validation.csproj");
        var aspireTestsProject = PathUtils.PathUnder(snapshotRoot, "Aspire", "ForgeTrust.AppSurface.Aspire.Tests",
            "ForgeTrust.AppSurface.Aspire.Tests.csproj");
        var docsTestsProject = PathUtils.PathUnder(snapshotRoot, "Web", "ForgeTrust.AppSurface.Docs.Tests",
            "ForgeTrust.AppSurface.Docs.Tests.csproj");
        var razorIntegrationProject = PathUtils.PathUnder(snapshotRoot, "Web", "ForgeTrust.RazorWire.IntegrationTests",
            "ForgeTrust.RazorWire.IntegrationTests.csproj");

        return new Dictionary<string, string>(PathComparer)
        {
            [PathUtils.PathUnder(snapshotRoot, "tools", "ForgeTrust.AppSurface.Evidence.Validation", "fixtures", "packed-host", "Program.cs")]
                = validationProject,
            [PathUtils.PathUnder(snapshotRoot, "tools", "ForgeTrust.AppSurface.Evidence.Validation", "fixtures", "packed-cli", "OwnedChildTests.cs")]
                = aspireTestsProject,
            [PathUtils.PathUnder(snapshotRoot, "Web", "ForgeTrust.AppSurface.Docs.Tests", "TestData", "Issue164CSharpApi", "ApiFixtures.cs")]
                = docsTestsProject,
            [PathUtils.PathUnder(snapshotRoot, "Web", "ForgeTrust.AppSurface.Docs.Tests", "TestData", "Issue164CSharpApi", "ChildFixtures.cs")]
                = docsTestsProject,
            [PathUtils.PathUnder(snapshotRoot, "Web", "ForgeTrust.RazorWire.IntegrationTests", "TestData", "Issue164CSharpApi", "ApiFixtures.cs")]
                = razorIntegrationProject,
            [PathUtils.PathUnder(snapshotRoot, "Web", "ForgeTrust.RazorWire.IntegrationTests", "TestData", "Issue164CSharpApi", "ChildFixtures.cs")]
                = razorIntegrationProject,
        };
    }

    private static async Task AddExplicitFixtureContextsAsync(CompilerWorkspace workspace,
        IReadOnlyDictionary<string, string> fixtureMappings,
        IReadOnlyDictionary<string, string> requestedByFullPath, IReadOnlyDictionary<string, ProjectInventory> inventories,
        IReadOnlySet<string> expandedProjects, IDictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext> result,
        CancellationToken cancellationToken)
    {
        var snapshotRoot = workspace.SnapshotRoot;
        await AddMappedFixtureContextsAsync().ConfigureAwait(false);
        await AddDeclaredStagedSourceContextsAsync().ConfigureAwait(false);

        async Task AddMappedFixtureContextsAsync()
        {
            // A fixture directory is one staged compilation. Different programs that share project references
            // must get separate syntax trees so multiple top-level entry points cannot change binding.
            foreach (var fixtureGroup in fixtureMappings
                         .GroupBy(item => (Project: item.Value, Directory: Path.GetDirectoryName(item.Key)!))
                         .OrderBy(group => group.Key.Project, PathComparer)
                         .ThenBy(group => group.Key.Directory, PathComparer))
            {
                var fixtures = fixtureGroup
                    .Select(item => item.Key)
                    .Where(File.Exists)
                    .OrderBy(path => path, PathComparer)
                    .ToArray();
                var project = fixtureGroup.Key.Project;
                if (!workspace.Includes(project))
                    continue;
                var expanded = expandedProjects.Contains(project);
                if (fixtures.Length == 0 || (!expanded && !fixtures.Any(requestedByFullPath.ContainsKey)))
                    continue;

                if (!inventories.TryGetValue(project, out var inventory))
                    throw new InvalidOperationException(
                        $"Path policy could not find the compiler project for explicit fixtures: '{RelativePath(snapshotRoot, project)}'.");
                foreach (var context in inventory.Contexts.OrderBy(item => item.TargetFramework, StringComparer.Ordinal))
                    await AddFixtureGroupAsync(project, context.TargetFramework, fixtureGroup.Key.Directory, fixtures,
                        assemblyName: null, expanded: expanded).ConfigureAwait(false);
            }
        }

        async Task AddDeclaredStagedSourceContextsAsync()
        {
            foreach (var inventory in inventories.Values.OrderBy(item => item.ProjectPath, PathComparer))
            {
                if (!workspace.Includes(inventory.ProjectPath))
                    continue;
                var expanded = expandedProjects.Contains(inventory.ProjectPath);
                foreach (var context in inventory.Contexts.OrderBy(item => item.TargetFramework, StringComparer.Ordinal))
                {
                    foreach (var source in context.StagedSources)
                    {
                        if (!IsContainedBy(snapshotRoot, source.Path) || !File.Exists(source.Path)
                            || !source.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException($"'{RelativePath(snapshotRoot, inventory.ProjectPath)}' declares a staged source that is not a C# file in the snapshot.");
                    }

                    foreach (var group in context.StagedSources.GroupBy(source => Path.GetDirectoryName(source.Path)!, PathComparer)
                                 .OrderBy(group => group.Key, PathComparer))
                    {
                        var fixturePaths = group.Select(source => source.Path).OrderBy(path => path, PathComparer).ToArray();
                        if (!expanded && !fixturePaths.Any(requestedByFullPath.ContainsKey))
                            continue;
                        var assemblyNames = group.Select(source => source.AssemblyName).Distinct(StringComparer.Ordinal).ToArray();
                        if (assemblyNames.Length != 1 || fixturePaths.Distinct(PathComparer).Count() != fixturePaths.Length)
                            throw new InvalidOperationException($"Staged fixtures in '{RelativePath(snapshotRoot, group.Key)}' require one assembly name and distinct source paths.");
                        await AddFixtureGroupAsync(inventory.ProjectPath, context.TargetFramework, group.Key, fixturePaths,
                            assemblyNames[0], expanded).ConfigureAwait(false);
                    }
                }
            }
        }

        async Task AddFixtureGroupAsync(string project, string framework, string directory, string[] fixturePaths,
            string? assemblyName, bool expanded)
        {
            if (await workspace.GetOrLoadAsync(new(project, framework), cancellationToken).ConfigureAwait(false) is not LoadedProjectContext loaded)
                throw new InvalidOperationException("Staged fixtures require the original owner compilation.");
            var compilePaths = fixturePaths.Where(loaded.SyntaxTrees.ContainsKey).ToArray();
            if (compilePaths.Length > 0)
                throw new InvalidOperationException($"Explicit compiler fixtures unexpectedly became normal Compile items in '{loaded.Owner}': "
                    + string.Join(", ", compilePaths.Select(path => RelativePath(snapshotRoot, path))));

            var fixtureTrees = await workspace.Models.ParseSyntaxTreesAsync(string.Empty, fixturePaths,
                loaded.Arguments, cancellationToken).ConfigureAwait(false);
            var fixtureCompilation = loaded.Compilation.AddSyntaxTrees(fixtureTrees);
            if (fixtureTrees.Any(tree => tree.GetRoot(cancellationToken).ChildNodes().OfType<GlobalStatementSyntax>().Any()))
                fixtureCompilation = fixtureCompilation.WithOptions(fixtureCompilation.Options.WithOutputKind(OutputKind.ConsoleApplication));
            if (assemblyName is not null)
                fixtureCompilation = fixtureCompilation.WithAssemblyName(assemblyName);
            var fixtureOwner = loaded.Owner with { FixtureDirectory = RelativePath(snapshotRoot, directory) };
            foreach (var (fixturePath, fixtureTree) in fixturePaths.Zip(fixtureTrees))
            {
                if (!requestedByFullPath.TryGetValue(fixturePath, out var relativePath))
                {
                    if (!expanded) continue;
                    relativePath = RelativePath(snapshotRoot, fixturePath);
                }
                if (!result.TryAdd((relativePath, fixtureOwner), new(relativePath, fixtureOwner, loaded.IsTest,
                        fixtureCompilation.GetSemanticModel(fixtureTree), expanded)))
                    throw new InvalidOperationException($"Multiple fixture contexts from '{fixtureOwner}' claim '{relativePath}'.");
            }
        }
    }

    private static IReadOnlyList<ProjectSelection> SelectProjectContexts(IEnumerable<ProjectInventory> inventories,
        IReadOnlyDictionary<string, string> requestedByFullPath, IReadOnlySet<string> expandedProjectPaths)
    {
        var selections = new List<ProjectSelection>();
        foreach (var inventory in inventories)
        {
            var isExpanded = expandedProjectPaths.Contains(inventory.ProjectPath);
            foreach (var context in inventory.Contexts)
            {
                if (!isExpanded && !context.CompilePaths.Any(requestedByFullPath.ContainsKey))
                    continue;

                selections.Add(new(new ProjectCaptureKey(inventory.ProjectPath, context.TargetFramework), isExpanded, context.CompilePaths));
            }
        }

        return selections;
    }

    private static string[] EnumerateFileBasedEntries(string root, CancellationToken cancellationToken)
    {
        var entries = new List<string>();
        foreach (var path in EnumerateCSharpSources(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasLeadingFileBasedDirective(path))
                entries.Add(path);
        }

        return entries.OrderBy(path => path, PathComparer).ToArray();
    }

    private static bool HasLeadingFileBasedDirective(string sourcePath) =>
        HasLeadingFileBasedDirective(File.ReadLines(sourcePath));

    /// <summary>Identifies a file-based SDK directive before the first C# token.</summary>
    /// <param name="sourceLines">The committed source lines, read in order.</param>
    /// <returns>Whether the file begins with a file-based directive or dotnet shebang after leading comments.</returns>
    internal static bool HasLeadingFileBasedDirective(IEnumerable<string> sourceLines)
    {
        var insideBlockComment = false;
        foreach (var rawLine in sourceLines)
        {
            var line = rawLine.AsSpan().TrimStart('\uFEFF');
            while (true)
            {
                line = line.TrimStart();
                if (line.Length == 0 || !insideBlockComment && line.StartsWith("//", StringComparison.Ordinal))
                    break;
                if (insideBlockComment)
                {
                    var end = line.IndexOf("*/", StringComparison.Ordinal);
                    if (end < 0)
                        break;
                    insideBlockComment = false;
                    line = line[(end + 2)..];
                    continue;
                }
                if (line.StartsWith("/*", StringComparison.Ordinal))
                {
                    insideBlockComment = true;
                    line = line[2..];
                    continue;
                }

                line = line.TrimEnd();
                return line.StartsWith("#:", StringComparison.Ordinal)
                    || line.StartsWith("#!/usr/bin/env dotnet", StringComparison.Ordinal);
            }
        }

        return false;
    }

    /// <summary>Maps SDK input names to both individual queries and batch task parameters.</summary>
    /// <remarks>Keep compiler arguments as items so MSBuild preserves their order and escaping.</remarks>
    private static class CaptureFields
    {
        internal const string Framework = "TargetFramework";
        internal const string IsTest = "IsTestProject";
        internal const string Generated = "CompilerGeneratedFilesOutputPath";
        internal const string Packages = "NuGetPackageRoot";
        internal const string Arguments = "CscCommandLineArgs";

        private static readonly (string Property, string Parameter)[] Properties =
        [
            (Framework, nameof(PathPolicyCaptureTask.Framework)),
            (IsTest, nameof(PathPolicyCaptureTask.IsTest)),
            (Generated, nameof(PathPolicyCaptureTask.Generated)),
            (Packages, nameof(PathPolicyCaptureTask.Packages)),
        ];

        /// <summary>Arguments that request the compiler response as SDK JSON after an individual build.</summary>
        internal static readonly IReadOnlyList<string> Query =
            ["-getItem:" + Arguments, "-getProperty:" + string.Join(',', Properties.Select(field => field.Property))];

        /// <summary>Creates the equivalent task attributes for each new batch target.</summary>
        internal static IEnumerable<XAttribute> TaskBindings()
        {
            foreach (var (property, parameter) in Properties)
                yield return new XAttribute(parameter, $"$({property})");
            yield return new XAttribute(nameof(PathPolicyCaptureTask.Arguments), $"@({Arguments})");
        }
    }

    private static CompilerCapture ParseCompilerCapture(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var properties = root.GetProperty("Properties");
        var items = root.GetProperty("Items");
        return new CompilerCapture(
            ReadProperty(properties, CaptureFields.Framework),
            CompilerCapture.ParseTestFlag(ReadProperty(properties, CaptureFields.IsTest)),
            ReadItemIdentities(items, CaptureFields.Arguments),
            ReadProperty(properties, CaptureFields.Generated),
            ReadProperty(properties, CaptureFields.Packages));
    }

    private static string ReadProperty(JsonElement properties, string name)
        => properties.GetProperty(name).GetString()!;

    private static string[] ReadItemPaths(JsonElement values)
        => values.EnumerateArray().Select(item => Path.GetFullPath(item.GetProperty("FullPath").GetString()!))
            .Distinct(PathComparer).ToArray();

    private static IReadOnlyList<string> ReadItemIdentities(JsonElement items, string name)
    {
        if (!items.TryGetProperty(name, out var values))
            return [];
        return values.EnumerateArray().Select(item => item.GetProperty("Identity").GetString() ?? string.Empty).ToArray();
    }

    private static PathPolicyOwner CreateOwner(string ownerPath, string targetFramework, string configuration)
        => new(ownerPath, targetFramework.Length == 0 ? "unspecified" : targetFramework, configuration);

    private static string StageName(string prefix, string stableName) => "path-policy-" + prefix + "-" + Hash(stableName);

    /// <summary>Execution limits and failure attribution for one SDK invocation.</summary>
    /// <param name="Kind">Work counted when the SDK process exits.</param>
    /// <param name="Name">Stable stage identifier and log filename stem within this configuration.</param>
    /// <param name="Timeout">Maximum duration of this attempt, independent of caller cancellation.</param>
    /// <param name="Operation">Diagnostic label identifying the work that failed.</param>
    /// <param name="Subject">Owner or configuration to report when a diagnostic has no more specific owner.</param>
    /// <param name="ResolveOwner">Optional lookup from the complete diagnostic to a more specific compiler owner.</param>
    private sealed record SdkStage(PathPolicyStageKind Kind, string Name, TimeSpan Timeout, string Operation, string Subject,
        Func<string, string?>? ResolveOwner = null)
    {
        /// <summary>Reports the most specific available owner before the command truncates a long diagnostic.</summary>
        internal InvalidOperationException Failure(int exitCode, string detail) =>
            new($"{Operation} failed for '{ResolveOwner?.Invoke(detail) ?? Subject}' with exit code {exitCode}. {detail}");
    }

    /// <summary>Reads an individual build or script query independently of its console diagnostics.</summary>
    /// <remarks>Each attempt needs a fresh file, including forced recompilation. Unlike direct MSBuild,
    /// dotnet build strips quotes before splitting the result switch on commas and semicolons.
    /// Never let it truncate a path and overwrite an unrelated file.</remarks>
    private static Task<string> RunSdkQueryAsync(CompilerWorkspace workspace, SdkStage stage, List<string> arguments,
        CancellationToken cancellationToken)
    {
        return HasSeparator(workspace.ScratchRoot)
            ? PathPolicyScratch.RunAsync("appsurface-query-", directory => QueryAsync(directory.FullName))
            : QueryAsync(workspace.ScratchRoot);

        static bool HasSeparator(string path) => path.AsSpan().ContainsAny(',', ';', '"');

        async Task<string> QueryAsync(string root)
        {
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
            // A system temporary path can also contain separators. In that case keep strict stdout
            // parsing instead of passing an ambiguous output switch or accepting a partial response.
            if (HasSeparator(root))
                return await RunSdkAsync(workspace, stage, start, cancellationToken).ConfigureAwait(false);

            var output = PathUtils.PathUnder(root, Guid.NewGuid().ToString("N") + ".json");
            start.ArgumentList.Add("-getResultOutputFile:" + output);
            await RunSdkAsync(workspace, stage, start, cancellationToken).ConfigureAwait(false);
            return await File.ReadAllTextAsync(output, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<string> RunSdkAsync(CompilerWorkspace workspace, SdkStage stage,
        System.Diagnostics.ProcessStartInfo start, CancellationToken cancellationToken)
    {
        // A cold runtime download can race checksum verification in the other configuration.
        // Give each distributed build its own cache, including when scanning an older base.
        workspace.Options.ConfigureDownloads(start.Environment, workspace.ScratchRoot);
        var logPath = PathUtils.PathUnder(workspace.LogDirectory, stage.Name + ".log");
        PackedProofProcess.Result process;
        try
        {
            process = await PackedProofProcess.RunAsync(stage.Name, start, logPath, cancellationToken, stage.Timeout,
                recordExit: workspace.RecordStage is { } record ? _ => record(stage.Kind) : null)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Compiler context stage '{stage.Name}' timed out after {stage.Timeout}.");
        }

        if (process.ExitCode == 0)
            return process.StandardOutput;

        var diagnostic = process.LogPath is { } log && File.Exists(log)
            ? File.ReadLines(log).FirstOrDefault(line => line.Contains("error ", StringComparison.OrdinalIgnoreCase)
                || line.Contains("error:", StringComparison.OrdinalIgnoreCase))
            : null;
        var detail = diagnostic is null
            ? "Verify the pinned SDK, the project's restore inputs and repository build prerequisites."
            : diagnostic.Trim();
        throw stage.Failure(process.ExitCode, detail);
    }

    /// <summary>Binds one configuration's SDK stages to the same snapshot and scratch directories.</summary>
    private sealed class CompilerWorkspace(string snapshotRoot, string dotnet, string scratchRoot, PathPolicyCompilationOptions options)
    {
        private PathPolicyFixtureFeed? _docsFeed;

        /// <summary>Shares fixture inputs across inventory, ordering restores and captures in this configuration only.</summary>
        internal PathPolicyProjectSettings ProjectSettings { get; } = options.ProjectSettings ?? new();
        private readonly Dictionary<ProjectCaptureKey, CapturedProject> _captures = [];
        /// <summary>Repository paths selected for each eligible owner at evaluation, before target execution.</summary>
        internal Dictionary<ProjectCaptureKey, string[]> AnalyzerPaths { get; } = [];
        /// <summary>All potentially selected compiler sources before the first build writes outputs.</summary>
        internal HashSet<string> Candidates { get; } = new(PathComparer);
        internal string SnapshotRoot { get; } = snapshotRoot;
        internal string Dotnet { get; } = dotnet;
        internal string ScratchRoot { get; } = scratchRoot;

        /// <summary>Builds Roslyn models only from inputs admitted for this workspace.</summary>
        internal PathPolicyModelBuilder Models { get; } = new(snapshotRoot, scratchRoot);

        internal string Configuration => options.Configuration;
        internal PathPolicyCompilationOptions Options => options;
        internal Action<string>? ReportProgress => options.ReportProgress;
        internal Action<PathPolicyStageKind>? RecordStage => options.RecordStage;
        internal string LogDirectory { get; } = PathUtils.PathUnder(scratchRoot, "path-policy-logs");

        /// <summary>Applies the same owner assignment to direct, staged, script and nearest-project captures.</summary>
        internal bool Includes(string path) => options.Shard is null
            || PathPolicyShard.ForOwner(RelativePath(SnapshotRoot, path)) == options.Shard;

        /// <summary>Identifies a capture in repository-relative diagnostics and source results.</summary>
        internal PathPolicyOwner OwnerFor(ProjectCaptureKey key) =>
            CreateOwner(RelativePath(SnapshotRoot, key.ProjectPath), key.TargetFramework, Configuration);

        /// <summary>Checks whether a completed capture can be skipped when restore changes the schedule.</summary>
        internal bool IsCaptured(ProjectCaptureKey key) => _captures.ContainsKey(key);

        /// <summary>Records a completed project capture and reports its count once, before any reuse.</summary>
        internal void RecordCapture(ProjectCaptureKey key, CapturedProject context)
        {
            _captures.Add(key, context);
            ReportProgress?.Invoke($"captured project context {_captures.Count}");
        }

        /// <summary>Reuses a completed capture or builds this project and framework individually on a cache miss.</summary>
        /// <remarks>Sequential callers share the context across normal, late source and explicit fixture selection.</remarks>
        internal async Task<CapturedProject> GetOrLoadAsync(ProjectCaptureKey key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_captures.TryGetValue(key, out var loaded))
            {
                loaded = await LoadProjectContextAsync(this, key, cancellationToken).ConfigureAwait(false);
                RecordCapture(key, loaded);
            }
            return loaded;
        }

        /// <summary>Uses the same verified packages or Docs overlay during ordering restore and individual capture.</summary>
        /// <param name="entry">Normalized repository-relative entry. Unmapped projects retain their own settings.</param>
        /// <param name="arguments">Command-line arguments to extend with the fixture inputs.</param>
        /// <param name="cancellationToken">Cancels feed preparation.</param>
        internal async Task AddFixtureArgumentsAsync(string entry, List<string> arguments, CancellationToken cancellationToken)
        {
            var inputs = await ProjectSettings.ResolveCompilerInputsAsync(entry, GetDocsFeedAsync, cancellationToken)
                .ConfigureAwait(false);
            if (inputs.RestoreArguments is not null)
                arguments.AddRange(inputs.RestoreArguments);
            if (inputs.DocsOverlayArgument is not null)
                arguments.Add(inputs.DocsOverlayArgument);
        }

        /// <summary>Prepares one Docs feed for the sequential compiler captures in this workspace.</summary>
        /// <param name="cancellationToken">Cancels feed preparation on a cache miss.</param>
        /// <returns>The workspace's source-built Docs feed.</returns>
        internal async Task<PathPolicyFixtureFeed> GetDocsFeedAsync(CancellationToken cancellationToken)
        {
            if (_docsFeed is null)
            {
                ReportProgress?.Invoke("building the DocsCandidate fixture feed");
                _docsFeed = await PathPolicyFixtureFeed.PrepareDocsAsync(
                    SnapshotRoot, ScratchRoot, Dotnet, Configuration, cancellationToken).ConfigureAwait(false);
                ReportProgress?.Invoke("built the DocsCandidate fixture feed");
            }
            return _docsFeed;
        }
    }

    private sealed record NormalizedPath(string RelativePath, string FullPath);

    /// <summary>Controls whether source selection includes every authored compiler input for this owner.</summary>
    private sealed record ProjectSelection(ProjectCaptureKey Key, bool IsExpanded, string[] CompilePaths);
}

/// <summary>Supplies project-specific SDK arguments for one snapshot and build configuration.</summary>
/// <param name="docsOverlayPath">Absolute path to the committed Docs project-reference overlay. Null uses the generated Docs feed.</param>
/// <param name="compatibilityInputs">Prepares verified Config feeds on the first Config compiler capture in this snapshot.</param>
internal sealed class PathPolicyProjectSettings(
    string? docsOverlayPath = null,
    Func<CancellationToken, Task<PathPolicyCompatibilityInputs>>? compatibilityInputs = null)
{
    private Task<PathPolicyCompatibilityInputs>? _preparedCompatibilityInputs;

    /// <summary>Raw head overlay passed to the SDK inventory worker. Null keeps ordinary package discovery.</summary>
    internal string? DocsOverlayPath { get; } = docsOverlayPath;

    /// <summary>Supplies the Docs import during both shared and automatic response-file discovery, without preparing packages.</summary>
    /// <param name="project">Absolute entry project in the current snapshot.</param>
    /// <param name="entry">Normalized repository-relative name used to identify the project family.</param>
    /// <param name="configuration">Configuration being inventoried.</param>
    /// <returns>Initial settings for evaluating this project and its explicit inner builds.</returns>
    internal PathPolicyBuildSettings InventorySettings(string project, string entry, string configuration) =>
        PathPolicyBuildSettings.ForCapture(project, entry, configuration, docsOverlayPath: DocsOverlayPath) with
        {
            DocsOverlayPath = OverlayFor(PathPolicyFixtureFeed.GetPackageFamily(entry)),
        };

    private string? OverlayFor(PathPolicyFixturePackages? family) =>
        family == PathPolicyFixturePackages.DocsCandidate ? DocsOverlayPath : null;

    /// <summary>Gets the MSBuild argument that binds Docs consumers to the source project in the snapshot.</summary>
    /// <param name="project">Normalized, repository-relative compiler entry project path.</param>
    /// <returns>The overlay argument for a Docs consumer, or null to use the regular compiler inputs.</returns>
    internal string? GetDocsOverlayArgument(string project) => GetDocsOverlayArgument(PathPolicyFixtureFeed.GetPackageFamily(project));

    /// <summary>Resolves the same fixture policy for compiler capture, preparing feeds only when needed.</summary>
    /// <param name="project">Normalized, repository-relative compiler entry project path.</param>
    /// <param name="prepareDocsFeed">Prepares the workspace's source-built Docs feed.</param>
    /// <param name="cancellationToken">Cancels input preparation.</param>
    /// <returns>The restore and overlay arguments for the compiler capture.</returns>
    internal async Task<(IReadOnlyList<string>? RestoreArguments, string? DocsOverlayArgument)> ResolveCompilerInputsAsync(
        string project, Func<CancellationToken, Task<PathPolicyFixtureFeed>> prepareDocsFeed, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var family = PathPolicyFixtureFeed.GetPackageFamily(project);
        var configFamily = PathPolicyCompatibilityInputs.GetConfigPackageFamily(family);
        var overlay = GetDocsOverlayArgument(family);
        IReadOnlyList<string>? resolved = null;
        if (configFamily is not null)
        {
            if (compatibilityInputs is null)
                throw new InvalidOperationException($"Config compiler capture requires verified compatibility package inputs for '{project}'.");

            _preparedCompatibilityInputs ??= compatibilityInputs(cancellationToken);
            var inputs = await _preparedCompatibilityInputs.ConfigureAwait(false);
            resolved = inputs.GetRestoreArguments(project);
        }
        else if (family is (PathPolicyFixturePackages.DocsCandidate or PathPolicyFixturePackages.DocsLikeC4Candidate) && overlay is null)
        {
            var feed = await prepareDocsFeed(cancellationToken).ConfigureAwait(false);
            resolved = feed.GetRestoreArguments(project);
        }
        return (resolved, overlay);
    }

    private string? GetDocsOverlayArgument(PathPolicyFixturePackages? family) =>
        OverlayFor(family) is { } path
            ? $"-p:{PathPolicyMsBuild.CaptureImportProperty}={PathPolicyMsBuild.EscapePath(path)}"
            : null;
}

/// <summary>A semantic model associated with one source path and the SDK compiler owner that compiled it.</summary>
/// <param name="Path">Repository-relative source path.</param>
/// <param name="Owner">The compiler owner and configuration.</param>
/// <param name="IsTest">Whether the owner is a test project.</param>
/// <param name="BoundModel">Reconstructed model for local checks and owners requiring fallback. Null for hosted results.</param>
/// <param name="ExpandedOwner">Whether the whole owner was selected for comparison.</param>
internal readonly record struct PathPolicySourceContext(string Path, PathPolicyOwner Owner, bool IsTest, SemanticModel? BoundModel,
    bool ExpandedOwner = false)
{
    /// <summary>The semantic model is available only on the reconstruction path.</summary>
    internal SemanticModel Model => BoundModel ?? throw new InvalidOperationException("This source was analyzed by the compiler.");

    /// <summary>Complete compiler findings, including an empty list for a clean source. Null requires local analysis.</summary>
    internal List<PathPolicyVerifier.Occurrence>? HostedFindings { get; init; }

    /// <summary>Nearest-project binding, used only if no partition found a primary owner in this configuration.</summary>
    internal bool Fallback { get; init; }

    /// <summary>Selection rule for a target-added source in an independently captured base.</summary>
    internal PathPolicyLateBinding? LateBinding { get; init; }
}

/// <summary>How an owner participates once the head findings determine the requested base paths.</summary>
internal enum PathPolicyOwnerSelection
{
    /// <summary>No requested input selects this owner.</summary>
    Excluded,
    /// <summary>An evaluated input selects this owner directly.</summary>
    Primary,
    /// <summary>The nearest project supplies the source only if no primary owner covers it.</summary>
    Fallback,
}

/// <summary>Replays the original selection for an input added by a target after MSBuild evaluation.</summary>
/// <param name="Triggers">Evaluated sources that would select this owner and framework for capture.</param>
/// <param name="Nearest">Whether this project can also serve as a nearest-project fallback for the input.</param>
internal sealed record PathPolicyLateBinding(string[] Triggers, bool Nearest)
{
    /// <summary>Prefers a requested trigger over nearest-project fallback, even for a nearby project.</summary>
    internal PathPolicyOwnerSelection SelectOwner(IReadOnlySet<string> requested)
    {
        if (Triggers.Any(requested.Contains))
            return PathPolicyOwnerSelection.Primary;
        return Nearest ? PathPolicyOwnerSelection.Fallback : PathPolicyOwnerSelection.Excluded;
    }
}

/// <summary>Identifies one compiler context independently of its diagnostic display.</summary>
/// <param name="EntryPath">Repository-relative project or file-based entry point.</param>
/// <param name="TargetFramework">Evaluated target framework, or <c>unspecified</c> when absent.</param>
/// <param name="Configuration">Build configuration used to acquire the compiler inputs.</param>
/// <param name="FixtureDirectory">Repository-relative directory for explicitly excluded fixtures, when present.</param>
internal readonly record struct PathPolicyOwner(
    string EntryPath, string TargetFramework, string Configuration, string? FixtureDirectory = null)
{
    /// <summary>Formats the owner for diagnostics and deterministic stage names.</summary>
    public override string ToString()
        => EntryPath + "|" + TargetFramework + "|" + Configuration
            + (FixtureDirectory is null ? "" : "|fixture:" + FixtureDirectory);
}
