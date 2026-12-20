using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Optional inputs that tune compiler-context discovery for one repository snapshot.</summary>
/// <param name="ExpandOwners">Project or file-based entry paths whose full C# compile sets must be included.</param>
/// <param name="LateSourceCandidates">Requested paths eligible for nearest-project discovery when item evaluation omits them. Null uses all requested source paths.</param>
/// <param name="Configuration">Build configuration used for SDK evaluation and compiler capture. Defaults to <c>Release</c>.</param>
/// <param name="ProjectSettings">Snapshot-specific Docs overlays and verified Config compatibility package inputs.</param>
/// <param name="ReportProgress">Optional synchronous observer for stage and completed-context counts.</param>
/// <remarks>Pass these inputs as a single value to <see cref="PathPolicyCompilation.LoadAsync"/>. A null value for this options object selects all documented defaults.</remarks>
internal sealed record PathPolicyCompilationOptions(
    IReadOnlyCollection<string>? ExpandOwners = null,
    IReadOnlyCollection<string>? LateSourceCandidates = null,
    string Configuration = "Release",
    PathPolicyProjectSettings? ProjectSettings = null,
    Action<string>? ReportProgress = null);

/// <summary>Loads semantic models from the SDK-evaluated compiler inputs for one isolated repository snapshot.</summary>
internal static class PathPolicyCompilation
{
    private const string EvaluationProperties =
        "-getProperty:TargetFramework,TargetFrameworks,IsTestProject,CompilerGeneratedFilesOutputPath,NuGetPackageRoot";
    private const string StagedSourceItem = "PathPolicyStagedSource";
    private const int MaximumEvaluationConcurrency = 4;
    private static readonly TimeSpan EvaluationTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CompilationTimeout = TimeSpan.FromMinutes(5);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>Loads contexts for requested sources and every source owned by an explicitly expanded project or script.</summary>
    /// <param name="snapshotRoot">The root of an isolated Git tree.</param>
    /// <param name="sourcePaths">Normalized repository-relative C# candidate paths.</param>
    /// <param name="dotnet">The pinned .NET SDK executable.</param>
    /// <param name="scratch">Run-owned scratch for compiler outputs and bounded process logs.</param>
    /// <param name="cancellationToken">Cancels evaluation, restore and compiler-context acquisition.</param>
    /// <param name="options">Optional owner expansion, late-source discovery, configuration, project settings and progress inputs.</param>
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
        options ??= new PathPolicyCompilationOptions();

        snapshotRoot = Path.GetFullPath(snapshotRoot);
        scratch = Path.GetFullPath(scratch);
        if (!Directory.Exists(snapshotRoot))
            throw new DirectoryNotFoundException($"Compiler snapshot root does not exist: '{snapshotRoot}'.");

        var workspace = new CompilerWorkspace(snapshotRoot, dotnet, scratch, options.Configuration,
            options.ProjectSettings ?? new PathPolicyProjectSettings(), options.ReportProgress);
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
        var inventories = await EvaluateProjectsAsync(workspace, projectPaths, cancellationToken)
            .ConfigureAwait(false);

        var requestedByFullPath = requested.ToDictionary(path => path.FullPath, path => path.RelativePath, PathComparer);
        var lateSources = options.LateSourceCandidates is null ? requested
            : NormalizePaths(snapshotRoot, options.LateSourceCandidates, "late source candidate");
        ExpandReferencingProjects(inventories.Values, expandedProjectPaths, cancellationToken);
        var projectSelections = SelectProjectContexts(inventories.Values, requestedByFullPath, expandedProjectPaths, workspace);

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
        options.ReportProgress?.Invoke($"evaluating {scriptCandidates.Length} file-based entries");
        foreach (var scriptPath in scriptCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evaluation = await EvaluateScriptAsync(workspace, scriptPath, cancellationToken)
                .ConfigureAwait(false);
            if (evaluation.ProjectReferences.Any(expandedProjectPaths.Contains))
                expandedScriptPaths.Add(scriptPath);
            if (expandedScriptPaths.Contains(scriptPath) || evaluation.CompilePaths.Any(requestedByFullPath.ContainsKey))
                scriptSelections.Add(scriptPath);
        }

        var result = new Dictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext>();
        var loadedProjects = new Dictionary<(string Project, string Framework), LoadedProjectContext>();

        options.ReportProgress?.Invoke($"capturing {projectSelections.Count} selected project contexts and {scriptSelections.Count} file-based entries");
        foreach (var selection in projectSelections.OrderBy(item => item.Owner.ToString(), StringComparer.Ordinal))
        {
            var loaded = await GetProjectContextAsync(selection.ProjectPath, selection.TargetFramework).ConfigureAwait(false);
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

        options.ReportProgress?.Invoke("checking fixture and fallback source ownership");
        await AddExplicitFixtureContextsAsync(snapshotRoot, requestedByFullPath, inventories, expandedProjectPaths, scratch,
            GetProjectContextAsync, result, cancellationToken).ConfigureAwait(false);
        await AddNearestProjectFallbackContextsAsync(snapshotRoot, lateSources, inventories,
            GetProjectContextAsync, result, cancellationToken).ConfigureAwait(false);

        return result.Values
            .OrderBy(context => context.Path, StringComparer.Ordinal)
            .ThenBy(context => context.Owner.ToString(), StringComparer.Ordinal)
            .ToArray();

        async Task<LoadedProjectContext> GetProjectContextAsync(string projectPath, string targetFramework)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (projectPath, targetFramework);
            if (loadedProjects.TryGetValue(key, out var loaded))
                return loaded;

            loaded = await LoadProjectContextAsync(workspace, projectPath, targetFramework, cancellationToken)
                .ConfigureAwait(false);
            loadedProjects.Add(key, loaded);
            options.ReportProgress?.Invoke($"captured project context {loadedProjects.Count}");
            return loaded;
        }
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

    private static async Task<IReadOnlyDictionary<string, ProjectInventory>> EvaluateProjectsAsync(CompilerWorkspace workspace,
        IReadOnlyCollection<string> projectPaths, CancellationToken cancellationToken)
    {
        using var concurrency = new SemaphoreSlim(MaximumEvaluationConcurrency);
        var results = new ConcurrentBag<ProjectInventory>();
        await Task.WhenAll(projectPaths.Select(async projectPath =>
        {
            await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results.Add(await EvaluateProjectAsync(workspace, projectPath, cancellationToken)
                    .ConfigureAwait(false));
            }
            finally
            {
                concurrency.Release();
            }
        })).ConfigureAwait(false);

        return results.OrderBy(project => project.ProjectPath, PathComparer)
            .ToDictionary(project => project.ProjectPath, PathComparer);
    }

    private static async Task<ProjectInventory> EvaluateProjectAsync(CompilerWorkspace workspace, string projectPath,
        CancellationToken cancellationToken)
    {
        var initial = await RunEvaluationAsync(workspace, projectPath, null, cancellationToken)
            .ConfigureAwait(false);
        var targetFrameworks = initial.TargetFrameworks;
        var contexts = new List<ProjectEvaluationContext>();

        if (targetFrameworks.Count > 1 || initial.TargetFramework.Length == 0 && targetFrameworks.Count > 0)
        {
            foreach (var framework in targetFrameworks)
            {
                var inner = await RunEvaluationAsync(workspace, projectPath, framework, cancellationToken)
                    .ConfigureAwait(false);
                contexts.Add(new(framework, inner.CompilePaths, inner.ProjectReferences, inner.StagedSources));
            }
        }
        else if (initial.TargetFramework.Length > 0)
        {
            contexts.Add(new(initial.TargetFramework, initial.CompilePaths, initial.ProjectReferences, initial.StagedSources));
        }

        return new(projectPath, contexts);
    }

    private static Task<EvaluationOutput> RunEvaluationAsync(CompilerWorkspace workspace, string projectPath,
        string? targetFramework, CancellationToken cancellationToken)
    {
        var relativeProject = RelativePath(workspace.SnapshotRoot, projectPath);
        var stage = StageName("items", targetFramework is null ? relativeProject : relativeProject + "|" + targetFramework);
        var arguments = new List<string>
        {
            "msbuild", projectPath, "-nologo", "-p:Configuration=" + workspace.Configuration,
            "-getItem:Compile,ProjectReference," + StagedSourceItem, EvaluationProperties,
        };
        if (targetFramework is not null)
            arguments.Add("-p:TargetFramework=" + targetFramework);
        UseFixtureBuildContext(relativeProject, arguments);
        if (workspace.ProjectSettings.GetDocsOverlayArgument(relativeProject) is { } docsOverlayArgument)
            arguments.Add(docsOverlayArgument);

        var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
        return RunSdkEvaluationAsync(stage, start, PathUtils.PathUnder(workspace.LogDirectory, stage + ".log"), EvaluationTimeout,
            operation: "MSBuild item evaluation", owner: relativeProject, cancellationToken);
    }

    private static async Task<LoadedProjectContext> LoadProjectContextAsync(CompilerWorkspace workspace, string projectPath,
        string targetFramework, CancellationToken cancellationToken)
    {
        var relativeProject = RelativePath(workspace.SnapshotRoot, projectPath);
        var owner = CreateOwner(relativeProject, targetFramework, workspace.Configuration);
        var ownerLabel = owner.ToString();
        var stage = StageName("compile", ownerLabel);
        // The snapshot already owns its bin and obj directories. Keeping the repository layout
        // lets imported tasks resolve sibling outputs through their normal paths.
        var inputs = await workspace.ProjectSettings.ResolveCompilerInputsAsync(relativeProject, workspace.GetDocsFeedAsync, cancellationToken)
            .ConfigureAwait(false);
        var arguments = CreateCompilerCaptureArguments(projectPath, relativeProject, workspace.Configuration,
            targetFramework: targetFramework, restoreArguments: inputs.RestoreArguments);
        if (inputs.DocsOverlayArgument is not null)
            arguments.Add(inputs.DocsOverlayArgument);

        var output = await CaptureCompilerArgumentsAsync(workspace, stage, ownerLabel,
            "SDK compiler-context acquisition", arguments, cancellationToken).ConfigureAwait(false);
        return await CreateLoadedContextAsync(workspace, owner, output, projectPath, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<LoadedProjectContext> LoadScriptContextAsync(CompilerWorkspace workspace, string scriptPath,
        CancellationToken cancellationToken)
    {
        var scriptRelative = RelativePath(workspace.SnapshotRoot, scriptPath);
        var artifacts = PathUtils.PathUnder(workspace.ScratchRoot, "path-policy-artifacts", Hash("script|" + scriptRelative));
        var stage = StageName("script", scriptRelative);
        var arguments = CreateCompilerCaptureArguments(scriptPath, scriptRelative, workspace.Configuration, artifactsPath: artifacts);

        var output = await CaptureCompilerArgumentsAsync(workspace, stage, scriptRelative,
            "File-based compiler-context acquisition", arguments, cancellationToken).ConfigureAwait(false);
        var owner = CreateOwner(scriptRelative, output.TargetFramework, workspace.Configuration);
        return await CreateLoadedContextAsync(workspace, owner, output, scriptPath, cancellationToken)
            .ConfigureAwait(false);
    }

    private static List<string> CreateCompilerCaptureArguments(string inputPath, string relativeInput, string configuration,
        string? artifactsPath = null, string? targetFramework = null, IReadOnlyList<string>? restoreArguments = null)
    {
        var arguments = new List<string> { "build", inputPath };
        if (artifactsPath is not null)
            arguments.AddRange(["--artifacts-path", artifactsPath]);

        arguments.AddRange([
            "--configuration", configuration,
            "-t:Build",
            "-p:ProvideCommandLineArgs=true", "-p:EmitCompilerGeneratedFiles=true",
            "-getItem:CscCommandLineArgs,Compile",
            EvaluationProperties,
        ]);
        if (restoreArguments is not null)
            arguments.AddRange(restoreArguments);
        else if (HasLockFile(inputPath))
            arguments.Add("-p:RestoreLockedMode=true");
        if (!string.IsNullOrEmpty(targetFramework))
            arguments.Add("-p:TargetFramework=" + targetFramework);
        UseFixtureBuildContext(relativeInput, arguments);
        return arguments;
    }

    private static async Task<EvaluationOutput> CaptureCompilerArgumentsAsync(CompilerWorkspace workspace,
        string stage, string owner, string operation, List<string> arguments,
        CancellationToken cancellationToken)
    {
        var output = await BuildAsync(stage + ".log", operation).ConfigureAwait(false);
        if (output.CompilerArguments.Count > 0)
            return output;

        // A prior build can let CoreCompile run incrementally without returning any arguments.
        // Force it to execute while retaining normal SDK targets and project-reference resolution.
        workspace.ReportProgress?.Invoke("retrying compiler capture with incremental outputs disabled");
        var forceOutput = PathUtils.PathUnder(workspace.ScratchRoot, stage + ".missing");
        arguments.Add("-p:NonExistentFile=" + forceOutput);
        return await BuildAsync(stage + "-capture.log", operation + " (forced capture)").ConfigureAwait(false);

        Task<EvaluationOutput> BuildAsync(string log, string operationName)
        {
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
            return RunSdkEvaluationAsync(stage, start, PathUtils.PathUnder(workspace.LogDirectory, log), CompilationTimeout,
                operation: operationName, owner: owner, cancellationToken);
        }
    }

    private static Task<EvaluationOutput> EvaluateScriptAsync(CompilerWorkspace workspace, string scriptPath,
        CancellationToken cancellationToken)
    {
        var scriptRelative = RelativePath(workspace.SnapshotRoot, scriptPath);
        var artifacts = PathUtils.PathUnder(workspace.ScratchRoot, "path-policy-artifacts", Hash("script|" + scriptRelative));
        var stage = StageName("script-items", scriptRelative);
        var arguments = new List<string>
        {
            "build", scriptPath, "--artifacts-path", artifacts, "--configuration", workspace.Configuration,
            "-getItem:Compile,ProjectReference", EvaluationProperties,
        };
        UseFixtureBuildContext(scriptRelative, arguments);

        var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
        return RunSdkEvaluationAsync(stage, start, PathUtils.PathUnder(workspace.LogDirectory, stage + ".log"), EvaluationTimeout,
            operation: "File-based SDK item evaluation", owner: scriptRelative, cancellationToken);
    }

    private static async Task<LoadedProjectContext> CreateLoadedContextAsync(CompilerWorkspace workspace, PathPolicyOwner owner,
        EvaluationOutput output, string projectPath, CancellationToken cancellationToken)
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

        var references = ResolveMetadataReferences(parsedArguments, projectDirectory, ownerLabel);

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
        CSharpCommandLineArguments arguments, string baseDirectory, string owner)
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
                resolved.Add(MetadataReference.CreateFromFile(referencePath, reference.Properties));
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

    private static async Task AddNearestProjectFallbackContextsAsync(string snapshotRoot,
        IReadOnlyList<NormalizedPath> lateSources, IReadOnlyDictionary<string, ProjectInventory> inventories,
        Func<string, string, Task<LoadedProjectContext>> getProjectContextAsync,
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

            var candidates = inventories.Values
                .Where(inventory => inventory.Contexts.Count > 0)
                .Select(inventory => (Inventory: inventory, Directory: Path.GetDirectoryName(inventory.ProjectPath)!))
                .Where(candidate => IsContainedBy(candidate.Directory, fullPath))
                .OrderByDescending(candidate => candidate.Directory.Length)
                .ToArray();
            if (candidates.Length == 0)
                continue;

            var nearestDirectory = candidates[0].Directory;
            foreach (var (inventory, _) in candidates.Where(candidate => PathComparer.Equals(candidate.Directory, nearestDirectory)))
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
                var loaded = await getProjectContextAsync(fallback.Inventory.ProjectPath, context.TargetFramework)
                    .ConfigureAwait(false);
                var selected = fallback.Paths.Where(loaded.CompilerSourcePaths.Contains)
                    .Select(path => (path, RelativePath(snapshotRoot, path)));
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

    private static async Task AddExplicitFixtureContextsAsync(string snapshotRoot,
        IReadOnlyDictionary<string, string> requestedByFullPath, IReadOnlyDictionary<string, ProjectInventory> inventories,
        IReadOnlySet<string> expandedProjects, string scratch, Func<string, string, Task<LoadedProjectContext>> getProjectContextAsync,
        IDictionary<(string Path, PathPolicyOwner Owner), PathPolicySourceContext> result, CancellationToken cancellationToken)
    {
        await AddMappedFixtureContextsAsync().ConfigureAwait(false);
        await AddDeclaredStagedSourceContextsAsync().ConfigureAwait(false);

        async Task AddMappedFixtureContextsAsync()
        {
            var validationProject = PathUtils.PathUnder(snapshotRoot, "tools", "ForgeTrust.AppSurface.Evidence.Validation",
                "ForgeTrust.AppSurface.Evidence.Validation.csproj");
            var aspireTestsProject = PathUtils.PathUnder(snapshotRoot, "Aspire", "ForgeTrust.AppSurface.Aspire.Tests",
                "ForgeTrust.AppSurface.Aspire.Tests.csproj");
            var docsTestsProject = PathUtils.PathUnder(snapshotRoot, "Web", "ForgeTrust.AppSurface.Docs.Tests",
                "ForgeTrust.AppSurface.Docs.Tests.csproj");
            var razorIntegrationProject = PathUtils.PathUnder(snapshotRoot, "Web", "ForgeTrust.RazorWire.IntegrationTests",
                "ForgeTrust.RazorWire.IntegrationTests.csproj");
            var fixtureMappings = new Dictionary<string, string>(PathComparer)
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
            var loaded = await getProjectContextAsync(project, framework).ConfigureAwait(false);
            var compilePaths = fixturePaths.Where(loaded.SyntaxTrees.ContainsKey).ToArray();
            if (compilePaths.Length > 0)
                throw new InvalidOperationException($"Explicit compiler fixtures unexpectedly became normal Compile items in '{loaded.Owner}': "
                    + string.Join(", ", compilePaths.Select(path => RelativePath(snapshotRoot, path))));

            var fixtureTrees = await ParseSyntaxTreesAsync(snapshotRoot, scratch, string.Empty, fixturePaths,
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
        IReadOnlyDictionary<string, string> requestedByFullPath, IReadOnlySet<string> expandedProjectPaths,
        CompilerWorkspace workspace)
    {
        var selections = new List<ProjectSelection>();
        foreach (var inventory in inventories)
        {
            var isExpanded = expandedProjectPaths.Contains(inventory.ProjectPath);
            foreach (var context in inventory.Contexts)
            {
                if (!isExpanded && !context.CompilePaths.Any(requestedByFullPath.ContainsKey))
                    continue;

                var projectRelative = RelativePath(workspace.SnapshotRoot, inventory.ProjectPath);
                selections.Add(new(inventory.ProjectPath, context.TargetFramework,
                    CreateOwner(projectRelative, context.TargetFramework, workspace.Configuration), isExpanded));
            }
        }

        return selections;
    }

    private static void ExpandReferencingProjects(IEnumerable<ProjectInventory> inventories,
        HashSet<string> expanded, CancellationToken cancellationToken)
    {
        if (expanded.Count == 0)
            return;

        var referencingProjects = inventories
            .SelectMany(project => project.Contexts.SelectMany(context => context.ProjectReferences)
                .Distinct(PathComparer).Select(reference => (Reference: reference, Project: project.ProjectPath)))
            .ToLookup(edge => edge.Reference, edge => edge.Project, PathComparer);
        var pending = new Queue<string>(expanded);
        while (pending.TryDequeue(out var project))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var referencingProject in referencingProjects[project])
                if (expanded.Add(referencingProject))
                    pending.Enqueue(referencingProject);
        }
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

    private static EvaluationOutput ParseEvaluation(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var properties = root.GetProperty("Properties");
        var items = root.GetProperty("Items");
        var targetFramework = ReadProperty(properties, "TargetFramework");
        var targetFrameworks = ReadProperty(properties, "TargetFrameworks")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var isTest = bool.TryParse(ReadProperty(properties, "IsTestProject"), out var testProject) && testProject;
        var compilePaths = ReadItemPaths(items.GetProperty("Compile"));
        var projectReferences = items.TryGetProperty("ProjectReference", out var references)
            ? ReadItemPaths(references) : [];
        var compilerArguments = ReadItemIdentities(items, "CscCommandLineArgs");
        var generatedFilesPath = ReadProperty(properties, "CompilerGeneratedFilesOutputPath");
        var nugetPackageRoot = ReadProperty(properties, "NuGetPackageRoot");
        var stagedSources = items.TryGetProperty(StagedSourceItem, out var sources)
            ? sources.EnumerateArray().Select(item => new StagedFixtureSource(
                Path.GetFullPath(item.GetProperty("FullPath").GetString()!),
                item.TryGetProperty("AssemblyName", out var name) ? name.GetString() : null)).ToArray()
            : [];
        return new(targetFramework, targetFrameworks, isTest, compilePaths, projectReferences, stagedSources,
            compilerArguments, generatedFilesPath, nugetPackageRoot);
    }

    private static string ReadProperty(JsonElement properties, string name)
        => properties.GetProperty(name).GetString()!;

    private static IReadOnlyList<string> ReadItemPaths(JsonElement values)
        => values.EnumerateArray().Select(item => Path.GetFullPath(item.GetProperty("FullPath").GetString()!))
            .Distinct(PathComparer).ToArray();

    private static IReadOnlyList<string> ReadItemIdentities(JsonElement items, string name)
    {
        if (!items.TryGetProperty(name, out var values))
            return [];
        return values.EnumerateArray().Select(item => item.GetProperty("Identity").GetString() ?? string.Empty).ToArray();
    }

    private static bool HasLockFile(string projectOrScriptPath)
    {
        var directory = Path.GetDirectoryName(projectOrScriptPath)!;
        return File.Exists(PathUtils.PathUnder(directory, "packages.lock.json"));
    }

    private static void UseFixtureBuildContext(string project, List<string> arguments)
    {
        // These consumers are built outside the repository by their regular smoke checks.
        var standaloneConsole = project == "examples/file-based-console/Program.cs";
        if (project.StartsWith("tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/consumer/", StringComparison.Ordinal)
            || standaloneConsole)
            arguments.AddRange(["-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false"]);
        // The standalone sample pins its versions in SDK directives.
        if (standaloneConsole)
            arguments.Add("-p:ManagePackageVersionsCentrally=false");
    }

    private static bool IsContainedBy(string root, string path)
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

    private static async Task<EvaluationOutput> RunSdkEvaluationAsync(string stage, System.Diagnostics.ProcessStartInfo start,
        string logPath, TimeSpan timeout, string operation, string owner, CancellationToken cancellationToken)
    {
        PackedProofProcess.Result process;
        try
        {
            process = await PackedProofProcess.RunAsync(stage, start, logPath, cancellationToken, timeout)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Compiler context stage '{stage}' timed out after {timeout}.");
        }

        if (process.ExitCode != 0)
            throw ProcessFailure(operation, owner, process);
        return ParseEvaluation(process.StandardOutput);
    }

    private static InvalidOperationException ProcessFailure(string operation, string owner, PackedProofProcess.Result process)
    {
        var diagnostic = process.LogPath is { } log && File.Exists(log)
            ? File.ReadLines(log).FirstOrDefault(line => line.Contains("error ", StringComparison.OrdinalIgnoreCase)
                || line.Contains("error:", StringComparison.OrdinalIgnoreCase))
            : null;
        var detail = diagnostic is null
            ? "Verify the pinned SDK, the project's restore inputs and repository build prerequisites."
            : diagnostic.Trim();
        return new($"{operation} failed for '{owner}' with exit code {process.ExitCode}. {detail}");
    }

    /// <summary>Binds one configuration's SDK stages to the same snapshot and scratch directories.</summary>
    private sealed class CompilerWorkspace(string snapshotRoot, string dotnet, string scratchRoot, string configuration,
        PathPolicyProjectSettings projectSettings, Action<string>? reportProgress)
    {
        private PathPolicyFixtureFeed? _docsFeed;
        internal string SnapshotRoot { get; } = snapshotRoot;
        internal string Dotnet { get; } = dotnet;
        internal string ScratchRoot { get; } = scratchRoot;
        internal string Configuration { get; } = configuration;
        internal PathPolicyProjectSettings ProjectSettings { get; } = projectSettings;
        internal string LogDirectory { get; } = PathUtils.PathUnder(scratchRoot, "path-policy-logs");
        internal Action<string>? ReportProgress { get; } = reportProgress;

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
    private sealed record StagedFixtureSource(string Path, string? AssemblyName);
    private sealed record ProjectEvaluationContext(string TargetFramework, IReadOnlyList<string> CompilePaths,
        IReadOnlyList<string> ProjectReferences, IReadOnlyList<StagedFixtureSource> StagedSources);
    private sealed record ProjectInventory(string ProjectPath, IReadOnlyList<ProjectEvaluationContext> Contexts);
    private sealed record ProjectSelection(string ProjectPath, string TargetFramework, PathPolicyOwner Owner, bool IsExpanded);
    private sealed record EvaluationOutput(string TargetFramework, IReadOnlyList<string> TargetFrameworks, bool IsTest,
        IReadOnlyList<string> CompilePaths, IReadOnlyList<string> ProjectReferences, IReadOnlyList<StagedFixtureSource> StagedSources,
        IReadOnlyList<string> CompilerArguments, string CompilerGeneratedFilesOutputPath,
        string NuGetPackageRoot);
    private sealed record LoadedProjectContext(PathPolicyOwner Owner, bool IsTest,
        CSharpCompilation Compilation, IReadOnlyDictionary<string, SyntaxTree> SyntaxTrees,
        IReadOnlySet<string> CompilerSourcePaths, CSharpCommandLineArguments Arguments);
}

/// <summary>Supplies project-specific SDK arguments for one snapshot and build configuration.</summary>
/// <param name="docsOverlayPath">Absolute path to the committed Docs project-reference overlay. Null uses the generated Docs feed.</param>
/// <param name="compatibilityInputs">Prepares verified Config feeds on the first Config compiler capture in this snapshot.</param>
internal sealed class PathPolicyProjectSettings(
    string? docsOverlayPath = null,
    Func<CancellationToken, Task<PathPolicyCompatibilityInputs>>? compatibilityInputs = null)
{
    private Task<PathPolicyCompatibilityInputs>? _preparedCompatibilityInputs;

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
        family == PathPolicyFixturePackages.DocsCandidate && docsOverlayPath is not null
            ? "-p:CustomAfterMicrosoftCommonTargets=" + docsOverlayPath
            : null;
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
