using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyProjectGraph;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Loads semantic models from the SDK-evaluated compiler inputs for one isolated repository snapshot.</summary>
internal static partial class PathPolicyCompilation
{
    private const string DefaultConfiguration = "Release";
    private static readonly TimeSpan EvaluationTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CompilationTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Loads contexts for requested sources and every source owned by an explicitly expanded project or script.</summary>
    /// <param name="snapshotRoot">The root of an isolated Git tree.</param>
    /// <param name="sourcePaths">Normalized repository-relative C# candidate paths.</param>
    /// <param name="dotnet">The pinned .NET SDK executable.</param>
    /// <param name="scratch">Run-owned scratch for compiler outputs and bounded process logs.</param>
    /// <param name="cancellationToken">Cancels evaluation, restore and compiler-context acquisition.</param>
    /// <param name="expandOwners">Candidate project or file-based entry paths whose full C# Compile sets are required.</param>
    /// <param name="lateSourceCandidates">Requested paths eligible for nearest-project discovery when item evaluation omitted them. Defaults to all requested paths.</param>
    /// <param name="configuration">Build configuration used for evaluation and compiler capture.</param>
    /// <param name="configBaseline">Pinned Git tree providing historical Config fixture packages, when needed.</param>
    /// <returns>One context per discovered source and compiler owner, ordered by source and owner.</returns>
    /// <remarks>The verifier determines which candidates must have an owner.</remarks>
    internal static async Task<IReadOnlyList<PathPolicySourceContext>> LoadAsync(string snapshotRoot,
        IReadOnlyCollection<string> sourcePaths, string dotnet, string scratch, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? expandOwners = null, IReadOnlyCollection<string>? lateSourceCandidates = null,
        string configuration = DefaultConfiguration, PathPolicyConfigFixtureBaseline? configBaseline = null)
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

        var workspace = new CompilerWorkspace(snapshotRoot, dotnet, scratch, configuration, configBaseline);
        Directory.CreateDirectory(workspace.LogDirectory);

        var requested = NormalizePaths(snapshotRoot, sourcePaths, "source");
        var expanded = NormalizePaths(snapshotRoot, expandOwners ?? [], "owner");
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
        var graph = await EvaluateProjectsAsync(workspace, projectPaths, cancellationToken)
            .ConfigureAwait(false);

        var requestedByFullPath = requested.ToDictionary(path => path.FullPath, path => path.RelativePath, PathComparer);
        var lateSources = lateSourceCandidates is null ? requested
            : NormalizePaths(snapshotRoot, lateSourceCandidates, "late source candidate");
        graph.ExpandConsumers(expandedProjectPaths, cancellationToken);
        var projectSelections = SelectProjectContexts(graph.Projects.Values, requestedByFullPath, expandedProjectPaths);
        var unclaimed = lateSources.Select(path => path.FullPath).ToHashSet(PathComparer);
        unclaimed.ExceptWith(graph.Projects.Values.SelectMany(project => project.Contexts).SelectMany(context => context.CompilePaths));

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
        var scriptSelections = new List<string>();
        foreach (var scriptPath in scriptCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evaluation = await EvaluateScriptAsync(workspace, scriptPath, cancellationToken)
                .ConfigureAwait(false);
            unclaimed.ExceptWith(evaluation.CompilePaths);
            if (evaluation.ProjectReferences.Any(expandedProjectPaths.Contains))
                expandedScriptPaths.Add(scriptPath);
            if (expandedScriptPaths.Contains(scriptPath) || evaluation.CompilePaths.Any(requestedByFullPath.ContainsKey))
                scriptSelections.Add(scriptPath);
        }

        var fixtures = ExplicitFixtureMappings(snapshotRoot);
        var selectedKeys = projectSelections.Select(item => item.Key).ToArray();
        var fallbackKeys = FallbackCaptureKeys(graph, fixtures, requestedByFullPath, unclaimed);
        await CaptureProjectsAsync(workspace, selectedKeys, fallbackKeys, graph, cancellationToken).ConfigureAwait(false);

        var result = new Dictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext>();
        foreach (var selection in projectSelections.OrderBy(item => workspace.OwnerFor(item.Key).ToString(), StringComparer.Ordinal))
        {
            var loaded = await workspace.GetOrLoadAsync(selection.Key, cancellationToken).ConfigureAwait(false);
            var selected = SelectCompilerSources(loaded, requestedByFullPath, snapshotRoot, snapshotSources, selection.IsExpanded);
            AddOwnedContexts(selected, loaded, result, selection.IsExpanded);
        }

        foreach (var scriptPath in scriptSelections.OrderBy(path => path, PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isExpanded = expandedScriptPaths.Contains(scriptPath);
            var loaded = await LoadScriptContextAsync(workspace, scriptPath, cancellationToken)
                .ConfigureAwait(false);
            var selected = SelectCompilerSources(loaded, requestedByFullPath, snapshotRoot, snapshotSources, isExpanded);
            AddOwnedContexts(selected, loaded, result, isExpanded);
        }

        await AddExplicitFixtureContextsAsync(workspace, fixtures, requestedByFullPath, graph.Projects, result, cancellationToken)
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
        var settings = PathPolicyBuildSettings.ForCapture(project, relative, workspace.Configuration);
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
            var stage = new SdkStage(StageName("items", relative + "|" + build.TargetFramework),
                EvaluationTimeout, "MSBuild item evaluation", relative);
            var output = PathUtils.PathUnder(workspace.ScratchRoot, Guid.NewGuid().ToString("N") + ".json");
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, build.InventoryArguments(project, output), workspace.SnapshotRoot);
            await RunSdkAsync(stage, start, workspace.LogDirectory, cancellationToken).ConfigureAwait(false);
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
        var stage = new SdkStage(StageName("items", Guid.NewGuid().ToString("N")),
            EvaluationTimeout, "MSBuild item evaluation", workspace.Configuration);
        var driver = PathUtils.PathUnder(workspace.ScratchRoot, stage.Name + ".proj");
        var inputs = PathUtils.PathUnder(workspace.ScratchRoot, stage.Name + ".json");
        var output = PathUtils.PathUnder(workspace.ScratchRoot, stage.Name + ".result.json");
        await File.WriteAllTextAsync(driver, $"""
            <Project>
              <UsingTask TaskName="{typeof(PathPolicyInventoryTask).FullName}"
                         AssemblyFile="{PathPolicyMsBuild.ValidatorReference}" />
              <Target Name="Inventory">
                <{nameof(PathPolicyInventoryTask)}
                    {nameof(PathPolicyInventoryTask.Input)}="$(MSBuildThisFileDirectory)$(MSBuildThisFileName).json"
                    {nameof(PathPolicyInventoryTask.Output)}="$(MSBuildThisFileDirectory)$(MSBuildThisFileName).result.json" />
              </Target>
            </Project>
            """, cancellationToken);
        var request = new PathPolicyInventoryRequest(workspace.SnapshotRoot, workspace.Configuration, projectPaths);
        await File.WriteAllTextAsync(inputs, JsonSerializer.Serialize(request), cancellationToken);
        var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet,
            ["msbuild", driver, "-nologo", "-verbosity:quiet", "-target:Inventory"], workspace.SnapshotRoot);
        start.Environment[PathPolicyMsBuild.ValidatorProperty] = typeof(PathPolicyCompilation).Assembly.Location;
        await RunSdkAsync(stage, start, workspace.LogDirectory, cancellationToken).ConfigureAwait(false);
        var inventories = JsonSerializer.Deserialize<ProjectInventory[]>(
            await File.ReadAllTextAsync(output, cancellationToken))!;
        if (!projectPaths.SequenceEqual(inventories.Select(item => item.ProjectPath), PathComparer))
            throw new InvalidOperationException("MSBuild returned an incomplete path-policy project inventory.");

        return inventories;
    }

    private static async Task<LoadedProjectContext> LoadProjectContextAsync(CompilerWorkspace workspace, ProjectCaptureKey key,
        CancellationToken cancellationToken)
    {
        var owner = workspace.OwnerFor(key);
        var relativeProject = owner.EntryPath;
        var ownerLabel = owner.ToString();
        var stage = new SdkStage(StageName("compile", ownerLabel), CompilationTimeout,
            "SDK compiler-context acquisition", ownerLabel);
        // The snapshot already owns its bin and obj directories. Keeping the repository layout
        // lets imported tasks resolve sibling outputs through their normal paths.
        var settings = PathPolicyBuildSettings.ForCapture(key.ProjectPath, relativeProject, workspace.Configuration, key.TargetFramework);
        var arguments = settings.CaptureArguments(key.ProjectPath);
        await workspace.AddFixtureArgumentsAsync(relativeProject, arguments, cancellationToken).ConfigureAwait(false);

        var output = await CaptureCompilerArgumentsAsync(workspace, stage, arguments, cancellationToken).ConfigureAwait(false);
        return await CreateLoadedContextAsync(workspace, owner, output, key.ProjectPath, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<LoadedProjectContext> LoadScriptContextAsync(CompilerWorkspace workspace, string scriptPath,
        CancellationToken cancellationToken)
    {
        var scriptRelative = RelativePath(workspace.SnapshotRoot, scriptPath);
        var artifacts = PathUtils.PathUnder(workspace.ScratchRoot, "path-policy-artifacts", Hash("script|" + scriptRelative));
        var stage = new SdkStage(StageName("script", scriptRelative), CompilationTimeout,
            "File-based compiler-context acquisition", scriptRelative);
        var settings = PathPolicyBuildSettings.ForCapture(scriptPath, scriptRelative, workspace.Configuration);
        var arguments = settings.CaptureArguments(scriptPath);
        arguments.AddRange(["--artifacts-path", artifacts]);

        var output = await CaptureCompilerArgumentsAsync(workspace, stage, arguments, cancellationToken).ConfigureAwait(false);
        var owner = CreateOwner(scriptRelative, output.TargetFramework, workspace.Configuration);
        return await CreateLoadedContextAsync(workspace, owner, output, scriptPath, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<CompilerCapture> CaptureCompilerArgumentsAsync(CompilerWorkspace workspace,
        SdkStage stage, List<string> arguments, CancellationToken cancellationToken)
    {
        arguments.AddRange(["-getItem:CscCommandLineArgs",
            "-getProperty:TargetFramework,IsTestProject,CompilerGeneratedFilesOutputPath,NuGetPackageRoot"]);
        var output = await BuildAsync(stage).ConfigureAwait(false);
        if (output.CompilerArguments.Count > 0)
            return output;

        // A prior build can let CoreCompile run incrementally without returning any arguments.
        // Force it to execute while retaining normal SDK targets and project-reference resolution.
        var forceOutput = PathUtils.PathUnder(workspace.ScratchRoot, stage.Name + ".missing");
        arguments.Add("-p:NonExistentFile=" + forceOutput);
        return await BuildAsync(stage with
        {
            Name = stage.Name + "-capture",
            Operation = stage.Operation + " (forced capture)",
        }).ConfigureAwait(false);

        async Task<CompilerCapture> BuildAsync(SdkStage attempt)
        {
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
            var json = await RunSdkAsync(attempt, start, workspace.LogDirectory, cancellationToken).ConfigureAwait(false);
            return ParseCompilerCapture(json);
        }
    }

    private static async Task<ProjectEvaluationContext> EvaluateScriptAsync(CompilerWorkspace workspace, string scriptPath,
        CancellationToken cancellationToken)
    {
        var scriptRelative = RelativePath(workspace.SnapshotRoot, scriptPath);
        var artifacts = PathUtils.PathUnder(workspace.ScratchRoot, "path-policy-artifacts", Hash("script|" + scriptRelative));
        var stage = new SdkStage(StageName("script-items", scriptRelative), EvaluationTimeout,
            "File-based SDK item evaluation", scriptRelative);
        var settings = PathPolicyBuildSettings.ForEvaluation(scriptRelative, workspace.Configuration);
        var arguments = settings.EvaluationArguments(scriptPath);
        arguments.AddRange(["--artifacts-path", artifacts, "-getItem:Compile,ProjectReference", "-getProperty:TargetFramework"]);

        var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
        var json = await RunSdkAsync(stage, start, workspace.LogDirectory, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        return ReadEvaluationContext(document.RootElement);
    }

    private static ProjectEvaluationContext ReadEvaluationContext(JsonElement root)
    {
        var items = root.GetProperty("Items");
        return new(ReadProperty(root.GetProperty("Properties"), "TargetFramework"),
            ReadItemPaths(items.GetProperty("Compile")), ReadItemPaths(items.GetProperty("ProjectReference")));
    }

    private static async Task<LoadedProjectContext> CreateLoadedContextAsync(CompilerWorkspace workspace, PathPolicyOwner owner,
        CompilerCapture output, string projectPath, CancellationToken cancellationToken,
        Dictionary<(string Path, MetadataReferenceProperties Properties), MetadataReference>? batchReferences = null)
    {
        var ownerLabel = owner.ToString();
        if (output.CompilerArguments.Count == 0)
            throw new InvalidOperationException($"SDK returned no C# compiler arguments for '{ownerLabel}'.");

        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var parsedArguments = CSharpCommandLineParser.Default.Parse(output.CompilerArguments,
            projectDirectory, sdkDirectory: null, additionalReferenceDirectories: string.Empty);
        if (parsedArguments.Errors.Length > 0)
            throw new InvalidOperationException($"Roslyn could not parse SDK compiler arguments for '{ownerLabel}': "
                + string.Join("; ", parsedArguments.Errors.Select(error => error.ToString())));

        var references = ResolveMetadataReferences(parsedArguments, projectDirectory, ownerLabel, batchReferences);

        var generatedFilesDirectory = ResolveGeneratedFilesDirectory(output.CompilerGeneratedFilesOutputPath,
            projectPath, workspace.SnapshotRoot, workspace.ScratchRoot, ownerLabel);
        if (!Directory.Exists(generatedFilesDirectory))
            throw new DirectoryNotFoundException($"SDK did not create the compiler-generated source directory for '{ownerLabel}': '{generatedFilesDirectory}'.");

        var compilerSourcePaths = parsedArguments.SourceFiles
            .Select(source => Path.GetFullPath(source.Path, projectDirectory))
            .Distinct(PathComparer)
            .ToArray();
        var generatedSources = Directory.EnumerateFiles(generatedFilesDirectory, "*.cs", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .OrderBy(path => path, PathComparer);
        var sourcePaths = compilerSourcePaths.Concat(generatedSources).Distinct(PathComparer).ToArray();
        var trees = await ParseSyntaxTreesAsync(workspace.SnapshotRoot, workspace.ScratchRoot, output.NuGetPackageRoot, sourcePaths,
            parsedArguments, cancellationToken).ConfigureAwait(false);
        var compilation = CSharpCompilation.Create(parsedArguments.CompilationName ?? Hash(ownerLabel), trees,
            references, (CSharpCompilationOptions)parsedArguments.CompilationOptions);
        var sourceTreeMap = trees.ToDictionary(tree => Path.GetFullPath(tree.FilePath), tree => tree, PathComparer);
        return new(owner, output.IsTest, compilation, sourceTreeMap,
            compilerSourcePaths.ToHashSet(PathComparer), parsedArguments);
    }

    private static IReadOnlyList<MetadataReference> ResolveMetadataReferences(
        CSharpCommandLineArguments arguments, string baseDirectory, string owner,
        Dictionary<(string Path, MetadataReferenceProperties Properties), MetadataReference>? batchReferences)
    {
        var resolved = new List<MetadataReference>(arguments.MetadataReferences.Length);
        foreach (var reference in arguments.MetadataReferences)
        {
            var referencePath = ResolveReferencePath(reference.Reference, baseDirectory,
                arguments.ReferencePaths);
            if (referencePath is null)
                throw new InvalidOperationException($"SDK compiler reference '{reference.Reference}' could not be resolved for '{owner}'.");

            try
            {
                var key = (referencePath, reference.Properties);
                if (batchReferences is null || !batchReferences.TryGetValue(key, out var metadata))
                {
                    metadata = MetadataReference.CreateFromFile(referencePath, reference.Properties);
                    batchReferences?.Add(key, metadata);
                }
                resolved.Add(metadata);
            }
            catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"SDK compiler reference '{reference.Reference}' could not be loaded for '{owner}'.",
                    exception);
            }
        }

        return resolved;
    }

    /// <summary>Resolves a recorded compiler reference in Roslyn search order.</summary>
    internal static string? ResolveReferencePath(string reference, string baseDirectory,
        IReadOnlyList<string> referenceDirectories)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return null;
        if (Path.IsPathRooted(reference))
        {
            var rootedPath = Path.GetFullPath(reference);
            return File.Exists(rootedPath) ? rootedPath : null;
        }

        var baseCandidate = Path.GetFullPath(reference, baseDirectory);
        if (File.Exists(baseCandidate))
            return baseCandidate;

        foreach (var directory in referenceDirectories)
        {
            // Roslyn resolves -lib directories against the compiler base before returning them.
            var directoryCandidate = Path.GetFullPath(reference, directory);
            if (File.Exists(directoryCandidate))
                return directoryCandidate;
        }

        return null;
    }

    private static async Task<IReadOnlyList<SyntaxTree>> ParseSyntaxTreesAsync(string snapshotRoot, string scratch,
        string nugetPackageRoot, IReadOnlyCollection<string> compilePaths, CSharpCommandLineArguments arguments,
        CancellationToken cancellationToken)
    {
        // Some restored targets add package-owned sources to the real compile, such as the
        // Microsoft.NET.Test.Sdk entry point. Use them for binding, never as candidate files.
        var compilerRoots = new List<string> { snapshotRoot, scratch };
        if (Path.IsPathFullyQualified(nugetPackageRoot))
            compilerRoots.Add(Path.GetFullPath(nugetPackageRoot));

        var trees = new List<SyntaxTree>(compilePaths.Count);
        foreach (var path in compilePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!compilerRoots.Any(root => IsContainedBy(root, path)))
                throw new InvalidOperationException($"Compiler source is outside this snapshot, scratch outputs, and restored packages: '{path}'.");
            if (!File.Exists(path))
                throw new FileNotFoundException($"SDK compiler input is missing from its snapshot or scratch output: '{path}'.", path);

            var source = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            var sourceText = SourceText.From(source, arguments.Encoding, arguments.ChecksumAlgorithm);
            trees.Add(CSharpSyntaxTree.ParseText(sourceText, arguments.ParseOptions, path));
        }

        return trees;
    }

    /// <summary>Resolves the SDK's generated-source directory within the isolated compiler inputs.</summary>
    internal static string ResolveGeneratedFilesDirectory(string generatedFilesPath, string projectPath,
        string snapshotRoot, string scratch, string owner)
    {
        if (string.IsNullOrWhiteSpace(generatedFilesPath))
            throw new InvalidOperationException($"SDK returned no compiler-generated source directory for '{owner}'.");

        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var normalizedGeneratedFilesPath = generatedFilesPath
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var generatedFilesDirectory = Path.GetFullPath(normalizedGeneratedFilesPath, projectDirectory);
        if (!IsContainedBy(snapshotRoot, generatedFilesDirectory) && !IsContainedBy(scratch, generatedFilesDirectory))
            throw new InvalidOperationException($"SDK compiler-generated source directory for '{owner}' is outside this snapshot and its scratch outputs: '{generatedFilesDirectory}'.");

        return generatedFilesDirectory;
    }

    private static void AddOwnedContexts(IEnumerable<(string FullPath, string RelativePath)> selectedSources, LoadedProjectContext loaded,
        IDictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext> result, bool expandedOwner = false)
    {
        foreach (var (fullPath, relativePath) in selectedSources.OrderBy(source => source.FullPath, PathComparer))
        {
            if (!loaded.SyntaxTrees.TryGetValue(fullPath, out var tree))
                throw new InvalidOperationException($"The SDK compiler inputs for '{loaded.Owner}' omitted selected source '{fullPath}'.");
            result[(relativePath, loaded.Owner)] = new(relativePath, loaded.Owner, loaded.IsTest,
                loaded.Compilation.GetSemanticModel(tree), expandedOwner);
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
        var coveredPaths = result.Keys.Select(key => key.Path).ToHashSet(StringComparer.Ordinal);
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
    private static IEnumerable<(string FullPath, string RelativePath)> SelectCompilerSources(LoadedProjectContext loaded,
        IReadOnlyDictionary<string, string> requestedByFullPath, string snapshotRoot, IReadOnlySet<string> snapshotSources, bool isExpanded)
    {
        foreach (var path in loaded.CompilerSourcePaths)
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
        IDictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext> result, CancellationToken cancellationToken)
    {
        var snapshotRoot = workspace.SnapshotRoot;
        foreach (var projectGroup in fixtureMappings.GroupBy(item => item.Value, PathComparer)
                     .OrderBy(group => group.Key, PathComparer))
        {
            var fixtures = projectGroup
                .Where(item => File.Exists(item.Key))
                .OrderBy(item => item.Key, PathComparer)
                .ToArray();
            if (!fixtures.Any(item => requestedByFullPath.ContainsKey(item.Key)))
                continue;

            if (!inventories.TryGetValue(projectGroup.Key, out var inventory))
                throw new InvalidOperationException(
                    $"Path policy could not find the compiler project for explicit fixtures: '{RelativePath(snapshotRoot, projectGroup.Key)}'.");
            foreach (var context in inventory.Contexts.OrderBy(item => item.TargetFramework, StringComparer.Ordinal))
            {
                var loaded = await workspace.GetOrLoadAsync(new(projectGroup.Key, context.TargetFramework), cancellationToken)
                    .ConfigureAwait(false);
                var fixturePaths = fixtures.Select(item => item.Key).ToArray();
                var compilePaths = fixturePaths.Where(loaded.SyntaxTrees.ContainsKey).ToArray();
                if (compilePaths.Length > 0)
                    throw new InvalidOperationException($"Explicit compiler fixtures unexpectedly became normal Compile items in '{loaded.Owner}': "
                        + string.Join(", ", compilePaths.Select(path => RelativePath(snapshotRoot, path))));

                var fixtureTrees = await ParseSyntaxTreesAsync(snapshotRoot, workspace.ScratchRoot, string.Empty, fixturePaths,
                    loaded.Arguments, cancellationToken).ConfigureAwait(false);
                var fixtureCompilation = loaded.Compilation.AddSyntaxTrees(fixtureTrees);
                var fixtureDirectory = RelativePath(snapshotRoot, Path.GetDirectoryName(fixturePaths[0])!);
                var fixtureOwner = loaded.Owner with { FixtureDirectory = fixtureDirectory };
                foreach (var (fixturePath, fixtureTree) in fixturePaths.Zip(fixtureTrees))
                {
                    if (!requestedByFullPath.TryGetValue(fixturePath, out var relativePath))
                        continue;
                    result[(relativePath, fixtureOwner)] = new(relativePath, fixtureOwner, loaded.IsTest,
                        fixtureCompilation.GetSemanticModel(fixtureTree));
                }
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

    private static CompilerCapture ParseCompilerCapture(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var properties = root.GetProperty("Properties");
        var items = root.GetProperty("Items");
        var targetFramework = ReadProperty(properties, "TargetFramework");
        var isTest = bool.TryParse(ReadProperty(properties, "IsTestProject"), out var testProject) && testProject;
        var compilerArguments = ReadItemIdentities(items, "CscCommandLineArgs");
        var generatedFilesPath = ReadProperty(properties, "CompilerGeneratedFilesOutputPath");
        var nugetPackageRoot = ReadProperty(properties, "NuGetPackageRoot");
        return new(targetFramework, isTest, compilerArguments, generatedFilesPath, nugetPackageRoot);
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

    /// <summary>Checks lexical containment of a resolved SDK path without following symbolic links.</summary>
    /// <param name="root">Absolute directory used for the boundary check.</param>
    /// <param name="path">Absolute path of a compiler input, output or target definition.</param>
    /// <returns>True for the root or a descendant. Siblings and paths on other volumes are outside.</returns>
    internal static bool IsContainedBy(string root, string path)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string RelativePath(string root, string path)
        => Path.GetRelativePath(root, Path.GetFullPath(path)).Replace(Path.DirectorySeparatorChar, '/');

    private static PathPolicyOwner CreateOwner(string ownerPath, string targetFramework, string configuration)
        => new(ownerPath, targetFramework.Length == 0 ? "unspecified" : targetFramework, configuration);

    private static string StageName(string prefix, string stableName) => "path-policy-" + prefix + "-" + Hash(stableName);

    private static string Hash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    /// <summary>Execution limits and failure attribution for one SDK invocation.</summary>
    /// <param name="Name">Stable stage identifier and log filename stem within this configuration.</param>
    /// <param name="Timeout">Maximum duration of this attempt, independent of caller cancellation.</param>
    /// <param name="Operation">Diagnostic label identifying the work that failed.</param>
    /// <param name="Subject">Owner or configuration to report when a diagnostic has no more specific owner.</param>
    /// <param name="ResolveOwner">Optional lookup from the complete diagnostic to a more specific compiler owner.</param>
    private sealed record SdkStage(string Name, TimeSpan Timeout, string Operation, string Subject,
        Func<string, string?>? ResolveOwner = null)
    {
        /// <summary>Reports the most specific available owner before the command truncates a long diagnostic.</summary>
        internal InvalidOperationException Failure(int exitCode, string detail) =>
            new($"{Operation} failed for '{ResolveOwner?.Invoke(detail) ?? Subject}' with exit code {exitCode}. {detail}");
    }

    private static async Task<string> RunSdkAsync(SdkStage stage, System.Diagnostics.ProcessStartInfo start,
        string logDirectory, CancellationToken cancellationToken)
    {
        var logPath = PathUtils.PathUnder(logDirectory, stage.Name + ".log");
        PackedProofProcess.Result process;
        try
        {
            process = await PackedProofProcess.RunAsync(stage.Name, start, logPath, cancellationToken, stage.Timeout)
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
    private sealed class CompilerWorkspace(string snapshotRoot, string dotnet, string scratchRoot, string configuration,
        PathPolicyConfigFixtureBaseline? configBaseline)
    {
        private readonly Dictionary<PathPolicyFixturePackages, PathPolicyFixtureFeed> _fixtureFeeds = [];
        private readonly Dictionary<ProjectCaptureKey, LoadedProjectContext> _captures = [];
        internal string SnapshotRoot { get; } = snapshotRoot;
        internal string Dotnet { get; } = dotnet;
        internal string ScratchRoot { get; } = scratchRoot;
        internal string Configuration { get; } = configuration;
        internal string LogDirectory { get; } = PathUtils.PathUnder(scratchRoot, "path-policy-logs");

        /// <summary>Identifies a capture in repository-relative diagnostics and source results.</summary>
        internal PathPolicyOwner OwnerFor(ProjectCaptureKey key) =>
            CreateOwner(RelativePath(SnapshotRoot, key.ProjectPath), key.TargetFramework, Configuration);

        /// <summary>Checks whether a completed capture can be skipped when restore changes the schedule.</summary>
        internal bool IsCaptured(ProjectCaptureKey key) => _captures.ContainsKey(key);

        /// <summary>Records a nonempty batch response exactly once. Empty responses require individual capture.</summary>
        internal void RecordBatchCapture(ProjectCaptureKey key, LoadedProjectContext context) => _captures.Add(key, context);

        /// <summary>Reuses a completed capture or builds this project and framework individually on a cache miss.</summary>
        /// <remarks>Sequential callers share the context across normal, late source and explicit fixture selection.</remarks>
        internal async Task<LoadedProjectContext> GetOrLoadAsync(ProjectCaptureKey key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_captures.TryGetValue(key, out var loaded))
            {
                loaded = await LoadProjectContextAsync(this, key, cancellationToken).ConfigureAwait(false);
                _captures.Add(key, loaded);
            }
            return loaded;
        }

        /// <summary>Applies the same isolated feed to a fixture's restore and capture, reusing one feed per family.</summary>
        /// <param name="entry">Repository-relative project path. Ordinary projects keep their authored settings.</param>
        /// <param name="arguments">SDK arguments to extend with the fixture's feed and lock settings.</param>
        /// <param name="cancellationToken">Cancels feed preparation on a cache miss.</param>
        internal async Task AddFixtureArgumentsAsync(string entry, List<string> arguments, CancellationToken cancellationToken)
        {
            if (PathPolicyFixtureFeed.GetPackageFamily(entry) is not { } family)
                return;
            if (!_fixtureFeeds.TryGetValue(family, out var feed))
            {
                feed = await PathPolicyFixtureFeed.PrepareAsync(SnapshotRoot, ScratchRoot, Dotnet, Configuration,
                    family, configBaseline, cancellationToken).ConfigureAwait(false);
                _fixtureFeeds.Add(family, feed);
            }
            feed.AddCompilerArguments(entry, arguments);
        }
    }

    private sealed record NormalizedPath(string RelativePath, string FullPath);

    /// <summary>Identifies a project build within one configuration and snapshot, independent of source selection.</summary>
    private readonly record struct ProjectCaptureKey(string ProjectPath, string TargetFramework)
    {
        public bool Equals(ProjectCaptureKey other) =>
            PathComparer.Equals(ProjectPath, other.ProjectPath) && TargetFramework == other.TargetFramework;

        public override int GetHashCode() => HashCode.Combine(PathComparer.GetHashCode(ProjectPath), TargetFramework);
    }

    /// <summary>Controls whether source selection includes every authored compiler input for this owner.</summary>
    private sealed record ProjectSelection(ProjectCaptureKey Key, bool IsExpanded);

    /// <summary>Compiler response shared by individual SDK builds and the batch capture task.</summary>
    /// <param name="TargetFramework">Framework evaluated by the SDK.</param>
    /// <param name="IsTest">Whether the owner is an MSBuild test project.</param>
    /// <param name="CompilerArguments">Ordered arguments from CoreCompile, empty when compilation was skipped.</param>
    /// <param name="CompilerGeneratedFilesOutputPath">Generated source directory as reported by the SDK.</param>
    /// <param name="NuGetPackageRoot">Package cache root used by this build, when available.</param>
    internal sealed record CompilerCapture(string TargetFramework, bool IsTest,
        IReadOnlyList<string> CompilerArguments,
        string CompilerGeneratedFilesOutputPath, string NuGetPackageRoot);

    private sealed record LoadedProjectContext(PathPolicyOwner Owner, bool IsTest,
        CSharpCompilation Compilation, IReadOnlyDictionary<string, SyntaxTree> SyntaxTrees,
        IReadOnlySet<string> CompilerSourcePaths, CSharpCommandLineArguments Arguments);
}

/// <summary>A semantic model associated with one source path and the SDK compiler owner that compiled it.</summary>
/// <param name="Path">Repository-relative source path.</param>
/// <param name="Owner">The compiler owner and configuration.</param>
/// <param name="IsTest">Whether the owner is a test project.</param>
/// <param name="Model">The source's semantic model in this compiler context.</param>
/// <param name="ExpandedOwner">Whether the whole owner was selected for comparison.</param>
internal readonly record struct PathPolicySourceContext(string Path, PathPolicyOwner Owner, bool IsTest, SemanticModel Model,
    bool ExpandedOwner = false);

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
