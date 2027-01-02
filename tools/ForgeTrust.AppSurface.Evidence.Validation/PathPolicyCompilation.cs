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
    /// <summary>One SDK inventory process for a response-file scope, including direct fallback queries.</summary>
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

/// <summary>Identifies which solution build owns the compiler inputs for one comparison.</summary>
internal enum SolutionBuildMode
{
    /// <summary>Build the restored head in the live checkout and verify it against the committed sources.</summary>
    SharedCheckout,
    /// <summary>Restore and build the selected predecessor projects inside the merge-base snapshot.</summary>
    FilteredBaseline,
}

/// <summary>Explicit build policy for one solution capture. A scoped scan omits this configuration.</summary>
/// <param name="Mode">Determines restore, project filtering, generated outputs and checkout validation.</param>
/// <param name="Root">Absolute build directory. Only the filtered baseline may build inside its own snapshot.</param>
internal sealed record PathPolicySolutionBuild(SolutionBuildMode Mode, string Root)
{
    /// <summary>Whether coverage will reuse the verified checkout's Release outputs.</summary>
    internal bool IsShared => Mode == SolutionBuildMode.SharedCheckout;

    /// <summary>Rejects an inconsistent build location before any SDK work touches the snapshot.</summary>
    /// <param name="snapshotRoot">Absolute root of the materialized Git tree.</param>
    internal void Validate(string snapshotRoot)
    {
        if (!Path.IsPathFullyQualified(Root) || !Enum.IsDefined(Mode))
            throw new ArgumentException("Solution capture requires an absolute root and a known build mode.");

        var sameRoot = PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root)),
            Path.TrimEndingDirectorySeparator(snapshotRoot));
        if (sameRoot == IsShared)
            throw new ArgumentException("The shared checkout must be separate from the snapshot and the filtered baseline must use its snapshot.");
    }
}

/// <summary>Controls source selection and compiler capture for a single snapshot and configuration.</summary>
/// <param name="ExpandOwners">Project or file-based entry paths whose full authored source sets are required. Defaults to none.</param>
/// <param name="LateSourceCandidates">Sources eligible for nearest-project discovery. Null includes all requested paths, an empty set disables it.</param>
/// <param name="Configuration">Build configuration for evaluation and capture. Defaults to Release.</param>
/// <param name="ProjectSettings">Snapshot-specific Docs overlays and verified Config compatibility package inputs.</param>
/// <param name="ReportProgress">Optional synchronous observer for phase changes, SDK durations and the number
/// of distinct project contexts captured in this configuration, including batch and individual builds.</param>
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
    /// <summary>Build the specified Release solution before isolated captures. Null keeps the scoped SDK route.</summary>
    internal PathPolicySolutionBuild? SolutionBuild { get; init; }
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
        options.SolutionBuild?.Validate(snapshotRoot);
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
        var graph = await EvaluateProjectsAsync(workspace, projectPaths, includeSources: true, cancellationToken)
            .ConfigureAwait(false);

        var requestedByFullPath = requested.ToDictionary(path => path.FullPath, path => path.RelativePath, PathComparer);
        var lateSources = options.LateSourceCandidates is null ? requested
            : NormalizePaths(snapshotRoot, options.LateSourceCandidates, "late source candidate");
        graph.ExpandConsumers(expandedProjectPaths, cancellationToken);
        var projectSelections = SelectProjectContexts(graph.Projects.Values, requestedByFullPath, expandedProjectPaths);
        // If every context already has a capture, late-source discovery cannot add
        // another project to the build order. Actual compiler inputs still decide ownership.
        var allProjectsSelected = projectSelections.Count == graph.Projects.Values.Sum(project => project.Contexts.Count);
        var unclaimed = new HashSet<string>(PathComparer);
        if (!allProjectsSelected)
        {
            unclaimed.UnionWith(lateSources.Select(path => path.FullPath));
            foreach (var context in graph.Projects.Values.SelectMany(project => project.Contexts))
            {
                unclaimed.ExceptWith(context.CompilePaths);
                unclaimed.ExceptWith(context.StagedSources.Select(source => source.Path));
            }
        }

        var expandedSourcePaths = expanded
            .Where(path => path.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(path => path.FullPath)
            .ToHashSet(PathComparer);
        // Expanded owners need the pre-build source set. Collect it during directive discovery
        // so a full scan walks the snapshot only once for C# files.
        var snapshotSources = new HashSet<string>(PathComparer);
        string[] scriptCandidates;
        if (requested.Length == 0 && expandedProjectPaths.Count == 0)
        {
            scriptCandidates = expandedSourcePaths.Where(path => File.Exists(path) && HasLeadingFileBasedDirective(path))
                .OrderBy(path => path, PathComparer).ToArray();
            if (scriptCandidates.Length > 0)
                snapshotSources.UnionWith(EnumerateCSharpSources(snapshotRoot));
        }
        else
        {
            var collectSources = expandedProjectPaths.Count > 0 || expandedSourcePaths.Count > 0;
            scriptCandidates = EnumerateFileBasedEntries(snapshotRoot, collectSources ? snapshotSources : null, cancellationToken);
        }

        // Both discovery paths return candidates in compiler order. Retain that order through selection.
        var scriptSelections = new List<(string Path, bool IsExpanded)>();
        options.ReportProgress?.Invoke($"evaluating {scriptCandidates.Length} file-based entries");
        foreach (var scriptPath in scriptCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A full head scan includes even sources supplied only by build targets.
            // Filtered predecessors retain their own selection.
            var isRequested = requestedByFullPath.ContainsKey(scriptPath);
            var isExpanded = expandedSourcePaths.Contains(scriptPath)
                || options.SolutionBuild is { IsShared: true } && isRequested;
            var canSkipEvaluation = allProjectsSelected && isRequested && isExpanded;
            if (!canSkipEvaluation)
            {
                var evaluation = await EvaluateScriptAsync(workspace, scriptPath, cancellationToken)
                    .ConfigureAwait(false);
                unclaimed.ExceptWith(evaluation.CompilePaths);
                isExpanded = isExpanded || evaluation.ProjectReferences.Any(expandedProjectPaths.Contains);
                if (!isExpanded && !evaluation.CompilePaths.Any(requestedByFullPath.ContainsKey))
                    continue;
            }

            scriptSelections.Add((scriptPath, isExpanded));
        }

        var fixtures = new Dictionary<string, string>(PathComparer);
        PathPolicyStagedPrograms.AddMappings(snapshotRoot, fixtures);
        var fixturePlan = new PathPolicyFixturePlan(snapshotRoot, fixtures, requestedByFullPath.ContainsKey,
            graph.Projects, expandedProjectPaths);
        // Staged sources require their owner's compiler model even without a direct Compile hit.
        // Admit those owners to the same checked batches without expanding their source selections.
        var selectedKeys = projectSelections.Select(item => item.Key).Union(fixturePlan.Owners).ToArray();
        // A nearest project is only a candidate until its actual compiler inputs claim the source.
        unclaimed.ExceptWith(fixtures.Keys);
        var fallbackKeys = LateCaptureKeys(graph, unclaimed).ToArray();
        options.ReportProgress?.Invoke($"capturing {selectedKeys.Length} selected project contexts and {scriptSelections.Count} file-based entries");
        if (options.SolutionBuild is { } solutionBuild)
        {
            var owners = selectedKeys.Union(fallbackKeys).ToHashSet();
            // Config packs its own Git archives with private caches. Join both operations before
            // supplemental restores consume those packages or scratch cleanup removes their inputs.
            await Task.WhenAll(
                new SolutionCapture(workspace, solutionBuild, requestedByFullPath).RunAsync(graph, owners, fixturePlan.Owners, cancellationToken),
                workspace.ProjectSettings.PrepareCompatibilityAsync(
                    owners.Select(key => workspace.OwnerFor(key).EntryPath), cancellationToken)).ConfigureAwait(false);
        }
        await CaptureProjectsAsync(workspace, selectedKeys, fallbackKeys, graph, cancellationToken).ConfigureAwait(false);

        var result = new Dictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext>();
        foreach (var selection in projectSelections.OrderBy(item => workspace.OwnerFor(item.Key).ToString(), StringComparer.Ordinal))
        {
            var loaded = await workspace.GetOrLoadAsync(selection.Key, cancellationToken).ConfigureAwait(false);
            var selected = SelectCompilerSources(loaded.CompilerSourcePaths, requestedByFullPath, snapshotRoot, snapshotSources, selection.IsExpanded);
            AddOwnedContexts(selected, loaded, result, selection.IsExpanded);
        }

        foreach (var (scriptPath, isExpanded) in scriptSelections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var loaded = await LoadScriptContextAsync(workspace, scriptPath, cancellationToken)
                .ConfigureAwait(false);
            var selected = SelectCompilerSources(loaded.CompilerSourcePaths, requestedByFullPath, snapshotRoot, snapshotSources, isExpanded);
            AddOwnedContexts(selected, loaded, result, isExpanded);
        }

        options.ReportProgress?.Invoke("checking fixture and fallback source ownership");
        await AddExplicitFixtureContextsAsync(workspace, fixturePlan, requestedByFullPath, result, cancellationToken)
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

    private static bool IsGeneratedDirectory(string name)
        => name is ".git" or "bin" or "obj" or "node_modules" or "artifacts" or "TestResults";

    private static async Task<PathPolicyProjectGraph> EvaluateProjectsAsync(CompilerWorkspace workspace,
        IReadOnlyCollection<string> projectPaths, bool includeSources, CancellationToken cancellationToken)
    {
        var responses = new ResponseFileLookup();
        var ordinary = new List<string>();
        var entries = new List<(string Project, ResponseFiles Files)>();
        foreach (var project in projectPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var files = responses.ForProject(project);
            if (files == default)
                ordinary.Add(project);
            else
                entries.Add((project, files));
        }

        // Keep the original capture order even when owners from a scope are interleaved.
        var evaluated = new Dictionary<string, ProjectInventory>(PathComparer);
        foreach (var scope in entries.GroupBy(entry => entry.Files, entry => entry.Project))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scope.Key.CanForward)
            {
                var batch = await EvaluateSharedProjectsAsync(workspace, scope.ToArray(), scope.Key, includeSources, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var inventory in batch)
                    evaluated.Add(inventory.ProjectPath, inventory);
            }
            else
            {
                foreach (var project in scope)
                    evaluated.Add(project, await EvaluateResponseFileProjectAsync(workspace, project, includeSources, cancellationToken)
                        .ConfigureAwait(false));
            }
        }
        var shared = ordinary.Count == 0 ? [] : await EvaluateSharedProjectsAsync(workspace,
            ordinary.ToArray(), default, includeSources, cancellationToken).ConfigureAwait(false);
        return new PathPolicyProjectGraph(entries.Select(entry => evaluated[entry.Project]).Concat(shared));
    }

    /// <summary>The two automatic files applied by MSBuild, in precedence order. Default means neither applies.</summary>
    /// <param name="DirectoryFile">Nearest Directory.Build.rsp, possibly above the snapshot.</param>
    /// <param name="ProjectFile">MSBuild.rsp beside the project, never inherited from a parent directory.</param>
    private readonly record struct ResponseFiles(string? DirectoryFile, string? ProjectFile)
    {
        /// <summary>Whether both paths survive MSBuild environment expansion and quoted include parsing literally.</summary>
        internal bool CanForward => IsLiteral(DirectoryFile) && IsLiteral(ProjectFile);

        private static bool IsLiteral(string? path) => path is null || path.IndexOfAny(['%', '"', '\r', '\n']) < 0;

        /// <summary>Lets the SDK read the original files and nested includes from a private driver directory.</summary>
        internal async Task WriteForwardsAsync(string directory, CancellationToken token)
        {
            // Even a project-only response needs an empty directory response to stop the
            // driver inheriting an unrelated Directory.Build.rsp from its scratch ancestors.
            await File.WriteAllTextAsync(PathUtils.PathUnder(directory, PathPolicyBuildSettings.DirectoryResponseFile),
                DirectoryFile is null ? string.Empty : $"@\"{DirectoryFile}\"", token).ConfigureAwait(false);
            if (ProjectFile is not null)
                await File.WriteAllTextAsync(PathUtils.PathUnder(directory, PathPolicyBuildSettings.ProjectResponseFile),
                    $"@\"{ProjectFile}\"", token).ConfigureAwait(false);
        }
    }

    /// <summary>Finds automatic MSBuild response files, probing each shared ancestor once per pass.</summary>
    /// <param name="root">Last directory to check, inclusive. Omit for SDK inventory. Solution capture checks only the snapshot.</param>
    private sealed class ResponseFileLookup(string? root = null)
    {
        private readonly Dictionary<string, string?> _directoryResponses = new(PathComparer);

        /// <summary>Checks whether solution capture must defer to the project's own command line.</summary>
        internal bool AppliesTo(string project) => ForProject(project) != default;

        /// <summary>Identifies projects that can share discovery without mixing response properties.</summary>
        internal ResponseFiles ForProject(string project)
        {
            var directory = Path.GetDirectoryName(project)!;
            var local = PathUtils.PathUnder(directory, PathPolicyBuildSettings.ProjectResponseFile);
            return new(DirectoryResponseFile(directory), File.Exists(local) ? local : null);
        }

        private string? DirectoryResponseFile(string directory)
        {
            if (_directoryResponses.TryGetValue(directory, out var found))
                return found;

            var path = PathUtils.PathUnder(directory, PathPolicyBuildSettings.DirectoryResponseFile);
            if (File.Exists(path))
                found = path;
            else if (!PathComparer.Equals(directory, root) && Path.GetDirectoryName(directory) is { } parent)
                found = DirectoryResponseFile(parent);
            _directoryResponses.Add(directory, found);
            return found;
        }
    }

    // Query the actual entry point when an absolute response path cannot be forwarded literally.
    // Only explicit inner builds can supply source owners, even during initial discovery.
    private static async Task<ProjectInventory> EvaluateResponseFileProjectAsync(CompilerWorkspace workspace,
        string project, bool includeSources, CancellationToken cancellationToken)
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
            var readSources = includeSources && build.TargetFramework is not null;
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet,
                build.InventoryArguments(project, output, readSources), workspace.SnapshotRoot);
            await RunSdkAsync(workspace, stage, start, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(output, cancellationToken).ConfigureAwait(false));
            var properties = document.RootElement.GetProperty("Properties");
            return (ReadEvaluationContext(document.RootElement, readSources), ReadProperty(properties, "TargetFrameworks"));
        }
    }

    private static async Task<ProjectInventory[]> EvaluateSharedProjectsAsync(CompilerWorkspace workspace,
        string[] projectPaths, ResponseFiles responses, bool includeSources, CancellationToken cancellationToken)
    {
        // Keep project paths out of the MSBuild command line and item syntax. The task
        // shares imports across ordinary projects without running their build targets.
        var hasResponses = responses != default;
        var phase = includeSources ? "discovery" : "ordering";
        var stage = new SdkStage(hasResponses ? PathPolicyStageKind.ResponseFileInventory : PathPolicyStageKind.Inventory,
            StageName("items", Guid.NewGuid().ToString("N")), EvaluationTimeout, "MSBuild item evaluation",
            hasResponses ? RelativePath(workspace.SnapshotRoot, projectPaths[0]) : workspace.Configuration,
            ResolveOwner: detail => projectPaths.Where(path => detail.Contains(path, StringComparison.Ordinal))
                .Select(path => RelativePath(workspace.SnapshotRoot, path)).FirstOrDefault(),
            ProgressSubject: $"{phase}, {projectPaths.Length} projects" +
                (hasResponses ? $" starting with {RelativePath(workspace.SnapshotRoot, projectPaths[0])}" : ""));
        var directory = workspace.ScratchRoot;
        if (hasResponses)
        {
            directory = Directory.CreateDirectory(PathUtils.PathUnder(directory, stage.Name)).FullName;
            await responses.WriteForwardsAsync(directory, cancellationToken).ConfigureAwait(false);
        }
        var driver = PathUtils.PathUnder(directory, hasResponses ? "inventory.proj" : stage.Name + ".proj");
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
            workspace.ProjectSettings.DocsOverlayPath, hasResponses, includeSources);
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
    /// <remarks>Only the immediate compiler retry reuses this build's successful restore. Initial builds
    /// still resolve the owner's lock, feed and references, even if another owner built it as a dependency.
    /// MSBuild resolves the result name in <paramref name="resultDirectory"/> inside the isolated snapshot.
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
        arguments.Add("--no-restore");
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

    private static ProjectEvaluationContext ReadEvaluationContext(JsonElement root, bool includeSources = true)
    {
        var items = root.GetProperty("Items");
        return new(ReadProperty(root.GetProperty("Properties"), "TargetFramework"),
            includeSources ? ReadItemPaths(items.GetProperty("Compile")) : [], ReadItemPaths(items.GetProperty("ProjectReference")))
        {
            StagedSources = includeSources && items.TryGetProperty(StagedFixtureSource.ItemName, out var sources)
                ? sources.EnumerateArray().Select(item => new StagedFixtureSource(
                    Path.GetFullPath(item.GetProperty("FullPath").GetString()!),
                    item.TryGetProperty("AssemblyName", out var name) ? name.GetString() : null)).ToArray()
                : [],
        };
    }

    private static void AddOwnedContexts(IEnumerable<(string FullPath, string RelativePath)> selectedSources, CapturedProject loaded,
        IDictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext> result, bool expandedOwner = false)
    {
        foreach (var (fullPath, relativePath) in selectedSources.OrderBy(source => source.FullPath, PathComparer))
            result[(relativePath, loaded.Owner)] = loaded.Source(fullPath, relativePath, expandedOwner);
    }

    /// <summary>Includes potential late-source owners in build ordering without expanding their source sets.</summary>
    private static IEnumerable<ProjectCaptureKey> LateCaptureKeys(PathPolicyProjectGraph graph, IReadOnlySet<string> unclaimed)
    {
        var fallback = new HashSet<string>(PathComparer);
        foreach (var path in unclaimed)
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
        var coveredPaths = result.Values.Select(source => source.Path).ToHashSet(StringComparer.Ordinal);
        var fallbackProjects = new Dictionary<string, (ProjectInventory Inventory, HashSet<string> Paths)>(PathComparer);
        foreach (var (relativePath, fullPath) in lateSources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (coveredPaths.Contains(relativePath))
                continue;

            foreach (var inventory in NearestProjects(inventories.Values, fullPath))
            {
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
                AddOwnedContexts(selected, loaded, result);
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

    private static async Task AddExplicitFixtureContextsAsync(CompilerWorkspace workspace, PathPolicyFixturePlan plan,
        IReadOnlyDictionary<string, string> requestedByFullPath,
        IDictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext> result, CancellationToken cancellationToken)
    {
        var snapshotRoot = workspace.SnapshotRoot;
        foreach (var (owner, directory, fixturePaths, assemblyName, expanded) in plan.Groups)
        {
            var captured = await workspace.GetOrLoadAsync(owner, cancellationToken).ConfigureAwait(false);
            var loaded = captured.FixtureModel
                ?? throw new InvalidOperationException("Staged fixtures require the original owner compilation.");
            var compilePaths = fixturePaths.Where(captured.CompilerSourcePaths.Contains).ToArray();
            if (compilePaths.Length > 0)
                throw new InvalidOperationException($"Explicit compiler fixtures unexpectedly became normal Compile items in '{loaded.Owner}': "
                    + string.Join(", ", compilePaths.Select(path => RelativePath(snapshotRoot, path))));

            var fixtureTrees = await workspace.Models.ParseSyntaxTreesAsync(string.Empty, fixturePaths,
                loaded.Arguments, cancellationToken).ConfigureAwait(false);
            var symbols = await PathPolicyStagedPrograms.PrepareFixtureCompilationAsync(snapshotRoot, directory, loaded, workspace.Models, cancellationToken);
            var fixtureCompilation = symbols.AddSyntaxTrees(fixtureTrees);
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
                if (!result.TryAdd((relativePath, fixtureOwner), new BoundSourceContext(relativePath, fixtureOwner, loaded.IsTest,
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

                selections.Add(new(new ProjectCaptureKey(inventory.ProjectPath, context.TargetFramework), isExpanded));
            }
        }

        return selections;
    }

    private static string[] EnumerateFileBasedEntries(string root, HashSet<string>? snapshotSources, CancellationToken cancellationToken)
    {
        var entries = new List<string>();
        foreach (var path in EnumerateCSharpSources(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            snapshotSources?.Add(path);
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
    /// <param name="ProgressSubject">Optional inventory scope or group of owners sharing one SDK duration. Defaults to the diagnostic subject.</param>
    private sealed record SdkStage(PathPolicyStageKind Kind, string Name, TimeSpan Timeout, string Operation, string Subject,
        Func<string, string?>? ResolveOwner = null, string? ProgressSubject = null)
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
        var logPath = PathUtils.PathUnder(workspace.LogDirectory, stage.Name + ".log");
        PackedProofProcess.Result process;
        long elapsedMilliseconds = 0;
        try
        {
            process = await PackedProofProcess.RunAsync(stage.Name, start, logPath, cancellationToken, stage.Timeout,
                recordExit: exit =>
                {
                    elapsedMilliseconds = exit.ElapsedMilliseconds;
                    workspace.RecordStage?.Invoke(stage.Kind);
                })
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Compiler context stage '{stage.Name}' timed out after {stage.Timeout}.");
        }

        // The solution already reports its own wall time. Keep the transcript intact
        // before notifying observers, and never include absolute SDK arguments.
        if (stage.Name != "solution" && workspace.ReportProgress is { } report)
        {
            var subject = PathPolicyVerifier.SafeText(stage.ProgressSubject ?? stage.Subject);
            report(FormattableString.Invariant($"SDK {stage.Kind} {elapsedMilliseconds}ms (exit {process.ExitCode}) {subject}"));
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
        internal string SnapshotRoot { get; } = snapshotRoot;
        internal string Dotnet { get; } = dotnet;
        internal string ScratchRoot { get; } = scratchRoot;

        /// <summary>Builds Roslyn models only from inputs admitted for this workspace.</summary>
        internal PathPolicyModelBuilder Models { get; } = new(snapshotRoot, scratchRoot);

        internal string Configuration => options.Configuration;
        internal Action<string>? ReportProgress => options.ReportProgress;
        internal Action<PathPolicyStageKind>? RecordStage => options.RecordStage;
        internal string LogDirectory { get; } = PathUtils.PathUnder(scratchRoot, "path-policy-logs");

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
    private sealed record ProjectSelection(ProjectCaptureKey Key, bool IsExpanded);
}

/// <summary>Supplies project-specific SDK arguments for one snapshot and build configuration.</summary>
/// <param name="docsOverlayPath">Absolute path to the committed Docs project-reference overlay. Null uses the generated Docs feed.</param>
/// <param name="compatibilityInputs">Prepares verified Config feeds once per snapshot that needs them.</param>
/// <param name="copyHistorical">Optional isolated copy of the same comparison's verified historical feed.
/// Supply only for the base scan. Candidate fixtures always use the snapshot-specific provider.</param>
internal sealed class PathPolicyProjectSettings(
    string? docsOverlayPath = null,
    Func<CancellationToken, Task<PathPolicyCompatibilityInputs>>? compatibilityInputs = null,
    Func<PathPolicyCompatibilityInputs>? copyHistorical = null)
{
    private Task<PathPolicyCompatibilityInputs>? _preparedCompatibilityInputs;
    private PathPolicyCompatibilityInputs? _historical;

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

    /// <summary>Uses the same feed selection for early preparation and the actual compiler restore.</summary>
    /// <param name="family">Fixture family of a selected project, or null for an ordinary build.</param>
    /// <returns>True for LikeC4 and for Docs consumers without the source overlay.</returns>
    internal bool RequiresDocsFeed(PathPolicyFixturePackages? family) =>
        family is (PathPolicyFixturePackages.DocsCandidate or PathPolicyFixturePackages.DocsLikeC4Candidate)
        && OverlayFor(family) is null;

    /// <summary>Gets the MSBuild argument that binds Docs consumers to the source project in the snapshot.</summary>
    /// <param name="project">Normalized, repository-relative compiler entry project path.</param>
    /// <returns>The overlay argument for a Docs consumer, or null to use the regular compiler inputs.</returns>
    internal string? GetDocsOverlayArgument(string project) => GetDocsOverlayArgument(PathPolicyFixtureFeed.GetPackageFamily(project));

    /// <summary>Prepares the isolated Config packages alongside the solution build only for selected Config owners.</summary>
    /// <param name="projects">Repository-relative project paths selected for this snapshot.</param>
    /// <param name="cancellationToken">Cancels package preparation.</param>
    /// <remarks>Call after inventory and before ordering restores. Scoped checks use the same provider on demand.</remarks>
    internal async Task PrepareCompatibilityAsync(IEnumerable<string> projects, CancellationToken cancellationToken)
    {
        // A candidate build already produces both families. Prefer that single preparation
        // regardless of owner order. Historical-only scans can use the copy on first restore.
        if (projects.FirstOrDefault(NeedsPackageBuild) is { } project)
            await GetCompatibilityInputsAsync(project, cancellationToken).ConfigureAwait(false);

        bool NeedsPackageBuild(string path) =>
            PathPolicyCompatibilityInputs.GetConfigPackageFamily(path) is { } family
            && (family != PathPolicyFixturePackages.ConfigHistorical || copyHistorical is null);
    }

    private Task<PathPolicyCompatibilityInputs> GetCompatibilityInputsAsync(string project, CancellationToken cancellationToken) =>
        _preparedCompatibilityInputs ??= compatibilityInputs?.Invoke(cancellationToken)
            ?? throw new InvalidOperationException($"Config compiler capture requires verified compatibility package inputs for '{project}'.");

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
            // Keep the same cache and lock for an ordering restore and its capture, even if a
            // late candidate requested a snapshot build between the two.
            var inputs = configFamily == PathPolicyFixturePackages.ConfigHistorical && copyHistorical is not null
                && (_historical is not null || _preparedCompatibilityInputs is null)
                ? _historical ??= copyHistorical()
                : await GetCompatibilityInputsAsync(project, cancellationToken).ConfigureAwait(false);
            resolved = inputs.GetRestoreArguments(project);
        }
        else if (RequiresDocsFeed(family))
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

/// <summary>One selected source in a compiler context. A linked source has a separate context for each owner.</summary>
/// <param name="Path">Repository-relative source path.</param>
/// <param name="Owner">The compiler owner and configuration.</param>
/// <param name="IsTest">Whether the owner is a test project.</param>
/// <param name="ExpandedOwner">Whether the whole owner was selected for comparison.</param>
internal abstract record PathPolicySourceContext(string Path, PathPolicyOwner Owner, bool IsTest, bool ExpandedOwner)
{
    /// <summary>Returns every occurrence, including an empty result for a verified clean source.</summary>
    /// <param name="cancellationToken">Cancels any outstanding semantic analysis.</param>
    internal abstract IReadOnlyList<PathPolicyVerifier.Occurrence> GetFindings(CancellationToken cancellationToken);
}

/// <summary>A bound source ready for semantic analysis in the compiler or the reconstructed compilation.</summary>
/// <param name="Path">Repository-relative source path.</param>
/// <param name="Owner">The compiler owner and configuration.</param>
/// <param name="IsTest">Whether the owner is a test project.</param>
/// <param name="Model">Roslyn model for this owner's syntax tree.</param>
/// <param name="ExpandedOwner">Whether the whole owner was selected. Defaults to false.</param>
internal sealed record BoundSourceContext(string Path, PathPolicyOwner Owner, bool IsTest, SemanticModel Model,
    bool ExpandedOwner = false) : PathPolicySourceContext(Path, Owner, IsTest, ExpandedOwner)
{
    /// <inheritdoc />
    internal override IReadOnlyList<PathPolicyVerifier.Occurrence> GetFindings(CancellationToken cancellationToken) =>
        PathPolicyVerifier.AnalyzeSource(this, cancellationToken);
}

/// <summary>A source whose complete findings were verified against the SDK compiler response.</summary>
/// <param name="Path">Repository-relative source path.</param>
/// <param name="Owner">The compiler owner and configuration.</param>
/// <param name="IsTest">Whether the owner is a test project.</param>
/// <param name="Findings">Accepted compiler results. An empty list means analysis completed without findings.</param>
/// <param name="ExpandedOwner">Whether the whole owner was selected.</param>
internal sealed record AnalyzedSourceContext(string Path, PathPolicyOwner Owner, bool IsTest,
    IReadOnlyList<PathPolicyVerifier.Occurrence> Findings, bool ExpandedOwner)
    : PathPolicySourceContext(Path, Owner, IsTest, ExpandedOwner)
{
    /// <inheritdoc />
    internal override IReadOnlyList<PathPolicyVerifier.Occurrence> GetFindings(CancellationToken cancellationToken) => Findings;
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
