using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ForgeTrust.AppSurface.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Loads semantic models from the SDK-evaluated compiler inputs for one isolated repository snapshot.</summary>
internal static class PathPolicyCompilation
{
    private const string Configuration = "Release";
    private const string EvaluationProperties =
        "-getProperty:TargetFramework,TargetFrameworks,IsTestProject,CompilerGeneratedFilesOutputPath,NuGetPackageRoot";
    private const int MaximumEvaluationConcurrency = 4;
    private static readonly TimeSpan EvaluationTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CompilationTimeout = TimeSpan.FromMinutes(5);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>Loads contexts for requested sources and every source owned by an explicitly expanded project or script.</summary>
    /// <param name="snapshotRoot">The root of an isolated Git tree.</param>
    /// <param name="sourcePaths">Normalized repository-relative C# paths requiring semantic contexts.</param>
    /// <param name="dotnet">The pinned .NET SDK executable.</param>
    /// <param name="scratch">Run-owned scratch for compiler outputs and bounded process logs.</param>
    /// <param name="cancellationToken">Cancels evaluation, restore and compiler-context acquisition.</param>
    /// <param name="expandOwners">Changed project or file-based entry paths whose full C# Compile sets are required.</param>
    /// <param name="requireAllSources">Whether every requested source must have an evaluated compiler context.</param>
    /// <returns>One deterministic context for each requested or expanded source and compiler owner.</returns>
    internal static async Task<IReadOnlyList<PathPolicySourceContext>> LoadAsync(string snapshotRoot,
        IReadOnlyCollection<string> sourcePaths, string dotnet, string scratch, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? expandOwners = null, bool requireAllSources = true)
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

        Directory.CreateDirectory(scratch);
        var logs = PathUtils.PathUnder(scratch, "path-policy-logs");
        Directory.CreateDirectory(logs);

        var requested = NormalizePaths(snapshotRoot, sourcePaths, "source");
        var expanded = NormalizePaths(snapshotRoot, expandOwners ?? [], "owner");
        foreach (var path in requested)
        {
            if (!path.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Path-policy source must be a C# file: '{path.RelativePath}'.", nameof(sourcePaths));
            if (!File.Exists(path.FullPath))
                throw new FileNotFoundException($"Requested compiler source is absent from this snapshot: '{path.RelativePath}'.", path.FullPath);
        }

        var projectPaths = requested.Length == 0
            ? ExistingExpandedProjects(expanded)
            : EnumerateProjectFiles(snapshotRoot).ToArray();
        var inventories = await EvaluateProjectsAsync(snapshotRoot, projectPaths, dotnet, logs, cancellationToken)
            .ConfigureAwait(false);

        var requestedByFullPath = requested.ToDictionary(path => path.FullPath, path => path.RelativePath, PathComparer);
        var expandedProjectPaths = expanded
            .Where(path => path.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && File.Exists(path.FullPath))
            .Select(path => path.FullPath)
            .ToHashSet(PathComparer);
        var projectSelections = SelectProjectContexts(inventories, requestedByFullPath, expandedProjectPaths, snapshotRoot);

        var fileBasedIncludes = ReadFileBasedIncludes(snapshotRoot, cancellationToken);
        var scriptRoots = FindFileBasedOwners(snapshotRoot, requested, expanded, fileBasedIncludes);
        var result = new Dictionary<(string Path, string Owner), PathPolicySourceContext>();
        var loadedProjects = new Dictionary<(string Project, string Framework), LoadedProjectContext>();

        foreach (var selection in projectSelections.OrderBy(item => item.Owner, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (selection.ProjectPath, selection.TargetFramework);
            if (!loadedProjects.TryGetValue(key, out var loaded))
            {
                loaded = await LoadProjectContextAsync(snapshotRoot, selection.ProjectPath, selection.TargetFramework,
                    dotnet, scratch, logs, cancellationToken).ConfigureAwait(false);
                loadedProjects.Add(key, loaded);
            }

            AddOwnedContexts(snapshotRoot, selection.Paths, loaded, result);
        }

        foreach (var scriptPath in scriptRoots.OrderBy(path => path, PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scriptRelative = RelativePath(snapshotRoot, scriptPath);
            var isExpanded = expanded.Any(owner => PathComparer.Equals(owner.FullPath, scriptPath));
            var loaded = await LoadScriptContextAsync(snapshotRoot, scriptPath, dotnet, scratch, logs, cancellationToken)
                .ConfigureAwait(false);
            var selected = SelectScriptSources(loaded, requestedByFullPath, snapshotRoot, isExpanded);
            if (selected.Count == 0)
                continue;

            var owner = CreateOwner(scriptRelative, loaded.TargetFramework);
            foreach (var (fullPath, sourceRelative) in selected)
                result[(sourceRelative, owner)] = new(sourceRelative, owner, loaded.IsTest,
                    loaded.Compilation.GetSemanticModel(loaded.SyntaxTrees[fullPath]));
        }

        await AddExplicitFixtureContextsAsync(snapshotRoot, requestedByFullPath, dotnet, scratch, logs,
            loadedProjects, result, cancellationToken).ConfigureAwait(false);

        if (requireAllSources)
        {
            foreach (var source in requested)
            {
                if (!result.Keys.Any(key => PathComparer.Equals(key.Path, source.RelativePath)))
                    throw new InvalidOperationException($"No evaluated SDK compiler context owns requested source '{source.RelativePath}'.");
            }
        }

        return result.Values
            .OrderBy(context => context.Path, StringComparer.Ordinal)
            .ThenBy(context => context.Owner, StringComparer.Ordinal)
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
            if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
                throw new ArgumentException($"The {role} path is not normalized and repository-relative: '{input}'.", nameof(paths));

            var fullPath = PathUtils.PathUnder(snapshotRoot, segments);
            normalized.TryAdd(string.Join('/', segments), new(string.Join('/', segments), fullPath));
        }

        return normalized.Values.OrderBy(path => path.RelativePath, StringComparer.Ordinal).ToArray();
    }

    private static string[] ExistingExpandedProjects(IReadOnlyCollection<NormalizedPath> expanded)
        => expanded.Where(path => path.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && File.Exists(path.FullPath))
            .Select(path => path.FullPath).OrderBy(path => path, PathComparer).ToArray();

    private static IEnumerable<string> EnumerateProjectFiles(string root)
    {
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.Count > 0)
        {
            var current = directories.Pop();
            foreach (var project in Directory.EnumerateFiles(current, "*.csproj", SearchOption.TopDirectoryOnly)
                         .OrderBy(path => path, PathComparer))
                yield return project;

            foreach (var directory in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly)
                         .Where(path => !IsGeneratedDirectory(Path.GetFileName(path)))
                         .OrderByDescending(path => path, PathComparer))
                directories.Push(directory);
        }
    }

    private static bool IsGeneratedDirectory(string name)
        => name is ".git" or "bin" or "obj" or "node_modules" or "artifacts" or "TestResults";

    private static async Task<IReadOnlyList<ProjectInventory>> EvaluateProjectsAsync(string snapshotRoot,
        IReadOnlyCollection<string> projectPaths, string dotnet, string logs, CancellationToken cancellationToken)
    {
        using var concurrency = new SemaphoreSlim(MaximumEvaluationConcurrency);
        var results = new ConcurrentBag<ProjectInventory>();
        await Task.WhenAll(projectPaths.Select(async projectPath =>
        {
            await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results.Add(await EvaluateProjectAsync(snapshotRoot, projectPath, dotnet, logs, cancellationToken)
                    .ConfigureAwait(false));
            }
            finally
            {
                concurrency.Release();
            }
        })).ConfigureAwait(false);

        return results.OrderBy(project => project.ProjectPath, PathComparer).ToArray();
    }

    private static async Task<ProjectInventory> EvaluateProjectAsync(string snapshotRoot, string projectPath,
        string dotnet, string logs, CancellationToken cancellationToken)
    {
        var initial = await RunEvaluationAsync(snapshotRoot, projectPath, null, dotnet, logs, cancellationToken)
            .ConfigureAwait(false);
        var targetFrameworks = initial.TargetFrameworks;
        var contexts = new List<ProjectEvaluationContext>();

        if (targetFrameworks.Count > 1 || initial.TargetFramework.Length == 0 && targetFrameworks.Count > 0)
        {
            foreach (var framework in targetFrameworks)
            {
                var inner = await RunEvaluationAsync(snapshotRoot, projectPath, framework, dotnet, logs, cancellationToken)
                    .ConfigureAwait(false);
                contexts.Add(new(framework, inner.IsTest, inner.CompilePaths));
            }
        }
        else if (initial.TargetFramework.Length > 0)
        {
            contexts.Add(new(initial.TargetFramework, initial.IsTest, initial.CompilePaths));
        }

        return new(projectPath, contexts);
    }

    private static async Task<EvaluationOutput> RunEvaluationAsync(string snapshotRoot, string projectPath,
        string? targetFramework, string dotnet, string logs, CancellationToken cancellationToken)
    {
        var relativeProject = RelativePath(snapshotRoot, projectPath);
        var stage = StageName("items", targetFramework is null ? relativeProject : relativeProject + "|" + targetFramework);
        var arguments = new List<string>
        {
            "msbuild", projectPath, "-nologo", "-p:Configuration=" + Configuration,
            "-getItem:Compile", EvaluationProperties,
        };
        if (targetFramework is not null)
            arguments.Add("-p:TargetFramework=" + targetFramework);
        UseFixtureBuildContext(relativeProject, arguments);

        var start = PackedProofProcess.CreateStartInfo(dotnet, arguments, snapshotRoot);
        var process = await RunProcessAsync(stage, start, PathUtils.PathUnder(logs, stage + ".log"),
            EvaluationTimeout, cancellationToken).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw ProcessFailure("MSBuild item evaluation", relativeProject, process);

        return ParseEvaluation(process.StandardOutput);
    }

    private static async Task<LoadedProjectContext> LoadProjectContextAsync(string snapshotRoot, string projectPath,
        string targetFramework, string dotnet, string scratch, string logs, CancellationToken cancellationToken)
    {
        var relativeProject = RelativePath(snapshotRoot, projectPath);
        var owner = CreateOwner(relativeProject, targetFramework);
        var stage = StageName("compile", owner);
        // The snapshot already owns its bin and obj directories. Keeping the repository layout
        // lets imported tasks resolve sibling outputs through their normal paths.
        var arguments = new List<string>
        {
            "build", projectPath, "--configuration", Configuration,
            "-t:Build",
            "-p:ProvideCommandLineArgs=true", "-p:EmitCompilerGeneratedFiles=true",
            "-getItem:CscCommandLineArgs,Compile",
            EvaluationProperties,
        };
        if (HasLockFile(projectPath))
            arguments.Add("-p:RestoreLockedMode=true");
        if (targetFramework.Length > 0)
            arguments.Add("-p:TargetFramework=" + targetFramework);
        UseFixtureBuildContext(relativeProject, arguments);

        var start = PackedProofProcess.CreateStartInfo(dotnet, arguments, snapshotRoot);
        var process = await RunProcessAsync(stage, start, PathUtils.PathUnder(logs, stage + ".log"),
            CompilationTimeout, cancellationToken).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw ProcessFailure("SDK compiler-context acquisition", owner, process);

        var output = ParseEvaluation(process.StandardOutput);
        if (output.CompilerArguments.Count == 0)
        {
            // An earlier owner may already have compiled this project as a dependency. Force
            // CoreCompile again while preserving normal project-reference resolution, which
            // imported SDK targets need to evaluate reference configurations.
            var forceOutput = PathUtils.PathUnder(scratch, stage + ".missing");
            arguments.Add("-p:NonExistentFile=" + forceOutput);
            start = PackedProofProcess.CreateStartInfo(dotnet, arguments, snapshotRoot);
            process = await RunProcessAsync(stage, start, PathUtils.PathUnder(logs, stage + "-capture.log"),
                CompilationTimeout, cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw ProcessFailure("SDK compiler-argument capture", owner, process);
            output = ParseEvaluation(process.StandardOutput);
        }
        return await CreateLoadedContextAsync(owner, output, projectPath, snapshotRoot, scratch, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<LoadedProjectContext> LoadScriptContextAsync(string snapshotRoot, string scriptPath,
        string dotnet, string scratch, string logs, CancellationToken cancellationToken)
    {
        var scriptRelative = RelativePath(snapshotRoot, scriptPath);
        var artifacts = PathUtils.PathUnder(scratch, "path-policy-artifacts", Hash("script|" + scriptRelative));
        var stage = StageName("script", scriptRelative);
        var arguments = new List<string>
        {
            "build", scriptPath, "--artifacts-path", artifacts, "--configuration", Configuration,
            "-t:Build",
            "-p:ProvideCommandLineArgs=true", "-p:EmitCompilerGeneratedFiles=true",
            "-getItem:CscCommandLineArgs,Compile",
            EvaluationProperties,
        };
        if (HasLockFile(scriptPath))
            arguments.Add("-p:RestoreLockedMode=true");

        var start = PackedProofProcess.CreateStartInfo(dotnet, arguments, snapshotRoot);
        var process = await RunProcessAsync(stage, start, PathUtils.PathUnder(logs, stage + ".log"),
            CompilationTimeout, cancellationToken).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw ProcessFailure("File-based compiler-context acquisition", scriptRelative, process);

        var output = ParseEvaluation(process.StandardOutput);
        var owner = CreateOwner(scriptRelative, output.TargetFramework);
        return await CreateLoadedContextAsync(owner, output, scriptPath, snapshotRoot, scratch,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<LoadedProjectContext> CreateLoadedContextAsync(string owner, EvaluationOutput output,
        string projectPath, string snapshotRoot, string scratch, CancellationToken cancellationToken)
    {
        if (output.CompilerArguments.Count == 0)
            throw new InvalidOperationException($"SDK returned no C# compiler arguments for '{owner}'.");

        var parsedArguments = CSharpCommandLineParser.Default.Parse(output.CompilerArguments,
            Path.GetDirectoryName(projectPath)!, sdkDirectory: null, additionalReferenceDirectories: string.Empty);
        if (parsedArguments.Errors.Length > 0)
            throw new InvalidOperationException($"Roslyn could not parse SDK compiler arguments for '{owner}': "
                + string.Join("; ", parsedArguments.Errors.Select(error => error.ToString())));

        var references = ResolveMetadataReferences(parsedArguments,
            parsedArguments.BaseDirectory ?? Path.GetDirectoryName(projectPath)!, owner);

        var generatedFilesDirectory = ResolveGeneratedFilesDirectory(output.CompilerGeneratedFilesOutputPath,
            projectPath, snapshotRoot, scratch, owner);
        if (!Directory.Exists(generatedFilesDirectory))
            throw new DirectoryNotFoundException($"SDK did not create the compiler-generated source directory for '{owner}': '{generatedFilesDirectory}'.");

        var generatedSources = Directory.EnumerateFiles(generatedFilesDirectory, "*.cs", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .OrderBy(path => path, PathComparer);
        var compilePaths = output.CompilePaths.Concat(generatedSources).Distinct(PathComparer).ToArray();
        var trees = await ParseSyntaxTreesAsync(snapshotRoot, scratch, output.NuGetPackageRoot, compilePaths, parsedArguments,
            cancellationToken).ConfigureAwait(false);
        var compilation = CSharpCompilation.Create(parsedArguments.CompilationName ?? Hash(owner), trees,
            references, (CSharpCompilationOptions)parsedArguments.CompilationOptions);
        var sourceTreeMap = trees.ToDictionary(tree => Path.GetFullPath(tree.FilePath), tree => tree, PathComparer);
        return new(owner, output.IsTest, output.TargetFramework, compilation, sourceTreeMap, parsedArguments);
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

    private static string? ResolveReferencePath(string reference, string baseDirectory,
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

    private static string ResolveGeneratedFilesDirectory(string generatedFilesPath, string projectPath,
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

    private static void AddOwnedContexts(string snapshotRoot, IEnumerable<string> selectedPaths, LoadedProjectContext loaded,
        IDictionary<(string Path, string Owner), PathPolicySourceContext> result)
    {
        foreach (var fullPath in selectedPaths.OrderBy(path => path, PathComparer))
        {
            if (!loaded.SyntaxTrees.TryGetValue(fullPath, out var tree))
                throw new InvalidOperationException($"The SDK compiler inputs for '{loaded.Owner}' omitted selected source '{fullPath}'.");
            var relativePath = RelativePath(snapshotRoot, fullPath);
            result[(relativePath, loaded.Owner)] = new(relativePath, loaded.Owner, loaded.IsTest,
                loaded.Compilation.GetSemanticModel(tree));
        }
    }

    private static IReadOnlyList<(string FullPath, string RelativePath)> SelectScriptSources(LoadedProjectContext loaded,
        IReadOnlyDictionary<string, string> requestedByFullPath, string snapshotRoot, bool isExpanded)
    {
        var selected = new SortedDictionary<string, string>(PathComparer);
        foreach (var path in loaded.SyntaxTrees.Keys)
        {
            if (requestedByFullPath.TryGetValue(path, out var relativePath))
                selected.TryAdd(path, relativePath);
            else if (isExpanded && IsSnapshotSource(snapshotRoot, path))
                selected.TryAdd(path, RelativePath(snapshotRoot, path));
        }

        return selected.Select(item => (item.Key, item.Value)).ToArray();
    }

    private static async Task AddExplicitFixtureContextsAsync(string snapshotRoot,
        IReadOnlyDictionary<string, string> requestedByFullPath, string dotnet, string scratch, string logs,
        IDictionary<(string Project, string Framework), LoadedProjectContext> loadedProjects,
        IDictionary<(string Path, string Owner), PathPolicySourceContext> result, CancellationToken cancellationToken)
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

        foreach (var projectGroup in fixtureMappings.GroupBy(item => item.Value, PathComparer)
                     .OrderBy(group => group.Key, PathComparer))
        {
            var fixtures = projectGroup
                .Where(item => File.Exists(item.Key))
                .OrderBy(item => item.Key, PathComparer)
                .ToArray();
            if (!fixtures.Any(item => requestedByFullPath.ContainsKey(item.Key)))
                continue;

            var inventory = await EvaluateProjectAsync(snapshotRoot, projectGroup.Key, dotnet, logs, cancellationToken)
                .ConfigureAwait(false);
            foreach (var context in inventory.Contexts.OrderBy(item => item.TargetFramework, StringComparer.Ordinal))
            {
                var key = (projectGroup.Key, context.TargetFramework);
                if (!loadedProjects.TryGetValue(key, out var loaded))
                {
                    loaded = await LoadProjectContextAsync(snapshotRoot, projectGroup.Key, context.TargetFramework,
                        dotnet, scratch, logs, cancellationToken).ConfigureAwait(false);
                    loadedProjects.Add(key, loaded);
                }

                var fixturePaths = fixtures.Select(item => item.Key).ToArray();
                var compilePaths = fixturePaths.Where(loaded.SyntaxTrees.ContainsKey).ToArray();
                if (compilePaths.Length > 0)
                    throw new InvalidOperationException($"Explicit compiler fixtures unexpectedly became normal Compile items in '{loaded.Owner}': "
                        + string.Join(", ", compilePaths.Select(path => RelativePath(snapshotRoot, path))));

                var fixtureTrees = await ParseSyntaxTreesAsync(snapshotRoot, scratch, string.Empty, fixturePaths,
                    loaded.Arguments, cancellationToken).ConfigureAwait(false);
                var fixtureCompilation = loaded.Compilation.AddSyntaxTrees(fixtureTrees);
                var fixtureDirectory = RelativePath(snapshotRoot, Path.GetDirectoryName(fixturePaths[0])!);
                var fixtureOwner = loaded.Owner + "|fixture:" + fixtureDirectory;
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

    private static IReadOnlyList<ProjectSelection> SelectProjectContexts(IReadOnlyList<ProjectInventory> inventories,
        IReadOnlyDictionary<string, string> requestedByFullPath, IReadOnlySet<string> expandedProjectPaths,
        string snapshotRoot)
    {
        var selections = new List<ProjectSelection>();
        foreach (var inventory in inventories)
        {
            var isExpanded = expandedProjectPaths.Contains(inventory.ProjectPath);
            foreach (var context in inventory.Contexts)
            {
                var paths = new HashSet<string>(PathComparer);
                foreach (var compilePath in context.CompilePaths)
                {
                    if (requestedByFullPath.ContainsKey(compilePath))
                        paths.Add(compilePath);
                    else if (isExpanded && IsSnapshotSource(snapshotRoot, compilePath))
                        paths.Add(compilePath);
                }

                if (paths.Count == 0)
                    continue;

                var projectRelative = RelativePath(snapshotRoot, inventory.ProjectPath);
                selections.Add(new(inventory.ProjectPath, context.TargetFramework,
                    CreateOwner(projectRelative, context.TargetFramework), paths));
            }
        }

        return selections;
    }

    private static FileBasedIncludeInventory ReadFileBasedIncludes(
        string snapshotRoot, CancellationToken cancellationToken)
    {
        var includedBy = new Dictionary<string, HashSet<string>>(PathComparer);
        var globIncludes = new List<FileBasedGlobInclude>();
        foreach (var file in EnumerateCSharpFiles(snapshotRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var include in ReadIncludes(file))
            {
                if (HasWildcard(include))
                {
                    globIncludes.Add(new(file, include));
                    continue;
                }

                var includedPath = ResolveInclude(snapshotRoot, file, include);
                if (includedPath is null)
                    continue;
                if (!includedBy.TryGetValue(includedPath, out var owners))
                    includedBy.Add(includedPath, owners = new(PathComparer));
                owners.Add(file);
            }
        }

        return new(includedBy, globIncludes);
    }

    private static IEnumerable<string> EnumerateCSharpFiles(string root)
    {
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.Count > 0)
        {
            var current = directories.Pop();
            foreach (var file in Directory.EnumerateFiles(current, "*.cs", SearchOption.TopDirectoryOnly)
                         .OrderBy(path => path, PathComparer))
                yield return file;
            foreach (var directory in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly)
                         .Where(path => !IsGeneratedDirectory(Path.GetFileName(path)))
                         .OrderByDescending(path => path, PathComparer))
                directories.Push(directory);
        }
    }

    private static IEnumerable<string> ReadIncludes(string sourcePath)
    {
        var lineNumber = 0;
        foreach (var line in File.ReadLines(sourcePath))
        {
            if (++lineNumber > 64)
                yield break;
            var trimmed = line.TrimStart();
            const string prefix = "#:include";
            if (!trimmed.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var value = trimmed[prefix.Length..].Trim();
            if (value.Length == 0)
                continue;
            if (value[0] == '"')
            {
                var endQuote = value.IndexOf('"', 1);
                if (endQuote > 1)
                    yield return value[1..endQuote];
                continue;
            }

            var end = value.IndexOfAny([' ', '\t']);
            yield return end < 0 ? value : value[..end];
        }
    }

    private static string? ResolveInclude(string snapshotRoot, string sourcePath, string include)
    {
        if (Path.IsPathRooted(include))
            return null;
        var sourceDirectory = Path.GetDirectoryName(sourcePath)!;
        var fullPath = Path.GetFullPath(include, sourceDirectory);
        if (!IsContainedBy(snapshotRoot, fullPath) || !File.Exists(fullPath))
            return null;
        return fullPath;
    }

    private static IReadOnlySet<string> FindFileBasedOwners(string snapshotRoot,
        IReadOnlyCollection<NormalizedPath> requested, IReadOnlyCollection<NormalizedPath> expanded,
        FileBasedIncludeInventory includes)
    {
        var result = new HashSet<string>(PathComparer);
        foreach (var owner in expanded.Where(path => path.RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            if (File.Exists(owner.FullPath))
                result.Add(owner.FullPath);

        foreach (var source in requested)
        {
            if (HasFileBasedDirective(source.FullPath))
                result.Add(source.FullPath);

            var pending = new Queue<string>();
            var visited = new HashSet<string>(PathComparer);
            pending.Enqueue(source.FullPath);
            while (pending.Count > 0)
            {
                var current = pending.Dequeue();
                if (!visited.Add(current) || !includes.IncludedBy.TryGetValue(current, out var owners))
                    continue;
                foreach (var owner in owners.OrderBy(path => path, PathComparer))
                {
                    result.Add(owner);
                    pending.Enqueue(owner);
                }
            }

            foreach (var include in includes.GlobIncludes)
                if (IncludePatternCouldMatch(snapshotRoot, include, source.FullPath))
                    result.Add(include.OwnerPath);
        }

        return result;
    }

    private static bool HasWildcard(string path) => path.IndexOfAny(['*', '?']) >= 0;

    private static bool IncludePatternCouldMatch(string snapshotRoot, FileBasedGlobInclude include, string sourcePath)
    {
        if (Path.IsPathRooted(include.Pattern))
            return false;

        var includeDirectory = Path.GetDirectoryName(include.OwnerPath)!;
        var normalizedPattern = Path.GetFullPath(include.Pattern, includeDirectory).Replace('\\', '/');
        var normalizedSource = Path.GetFullPath(sourcePath).Replace('\\', '/');
        if (!IsContainedBy(snapshotRoot, normalizedPattern.Replace('*', 'x').Replace('?', 'x')))
            return false;

        var expression = Regex.Escape(normalizedPattern)
            .Replace("\\*\\*/", "(?:.*/)?", StringComparison.Ordinal)
            .Replace("\\*\\*", ".*", StringComparison.Ordinal)
            .Replace("\\*", "[^/]*", StringComparison.Ordinal)
            .Replace("\\?", "[^/]", StringComparison.Ordinal);
        var options = RegexOptions.CultureInvariant | RegexOptions.Singleline;
        if (PathComparer == StringComparer.OrdinalIgnoreCase)
            options |= RegexOptions.IgnoreCase;
        return Regex.IsMatch(normalizedSource, "^" + expression + "$", options);
    }

    private static bool HasFileBasedDirective(string sourcePath)
        => File.ReadLines(sourcePath).Take(64).Any(line =>
        {
            var trimmed = line.TrimStart();
            return trimmed.StartsWith("#:", StringComparison.Ordinal)
                || trimmed.Equals("#!/usr/bin/env dotnet", StringComparison.Ordinal)
                || trimmed.StartsWith("#!/usr/bin/env dotnet ", StringComparison.Ordinal)
                || trimmed.StartsWith("#!/usr/bin/env dotnet\t", StringComparison.Ordinal);
        });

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
        var compilePaths = ReadCompilePaths(items);
        var compilerArguments = ReadItemIdentities(items, "CscCommandLineArgs");
        var generatedFilesPath = ReadProperty(properties, "CompilerGeneratedFilesOutputPath");
        var nugetPackageRoot = ReadProperty(properties, "NuGetPackageRoot");
        return new(targetFramework, targetFrameworks, isTest, compilePaths, compilerArguments, generatedFilesPath, nugetPackageRoot);
    }

    private static string ReadProperty(JsonElement properties, string name)
        => properties.GetProperty(name).GetString()!;

    private static IReadOnlyList<string> ReadCompilePaths(JsonElement items)
    {
        if (!items.TryGetProperty("Compile", out var values))
            return [];
        return values.EnumerateArray().Select(item => Path.GetFullPath(item.GetProperty("FullPath").GetString()!))
            .Distinct(PathComparer).ToArray();
    }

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
        // The evidence producer copies these authored consumers outside the repository template.
        // Preserve their own package props and lockfile, without importing monorepo build defaults.
        if (project.StartsWith("tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/consumer/", StringComparison.Ordinal))
            arguments.AddRange(["-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false"]);
    }

    private static bool IsSnapshotSource(string snapshotRoot, string path)
        => Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase)
            && IsContainedBy(snapshotRoot, path) && File.Exists(path);

    private static bool IsContainedBy(string root, string path)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string RelativePath(string root, string path)
        => Path.GetRelativePath(root, Path.GetFullPath(path)).Replace(Path.DirectorySeparatorChar, '/');

    private static string CreateOwner(string ownerPath, string targetFramework)
        => ownerPath + "|" + (targetFramework.Length == 0 ? "unspecified" : targetFramework) + "|" + Configuration;

    private static string StageName(string prefix, string stableName) => "path-policy-" + prefix + "-" + Hash(stableName);

    private static string Hash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    private static async Task<PackedProofProcess.Result> RunProcessAsync(string stage, System.Diagnostics.ProcessStartInfo start,
        string logPath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await PackedProofProcess.RunAsync(stage, start, logPath, cancellationToken, timeout)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Compiler context stage '{stage}' timed out after {timeout}.");
        }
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

    private sealed record NormalizedPath(string RelativePath, string FullPath);
    private sealed record ProjectEvaluationContext(string TargetFramework, bool IsTest, IReadOnlyList<string> CompilePaths);
    private sealed record ProjectInventory(string ProjectPath, IReadOnlyList<ProjectEvaluationContext> Contexts);
    private sealed record ProjectSelection(string ProjectPath, string TargetFramework, string Owner, IReadOnlyCollection<string> Paths);
    private sealed record EvaluationOutput(string TargetFramework, IReadOnlyList<string> TargetFrameworks, bool IsTest,
        IReadOnlyList<string> CompilePaths, IReadOnlyList<string> CompilerArguments, string CompilerGeneratedFilesOutputPath,
        string NuGetPackageRoot);
    private sealed record FileBasedGlobInclude(string OwnerPath, string Pattern);
    private sealed record FileBasedIncludeInventory(IReadOnlyDictionary<string, HashSet<string>> IncludedBy,
        IReadOnlyList<FileBasedGlobInclude> GlobIncludes);
    private sealed record LoadedProjectContext(string Owner, bool IsTest, string TargetFramework,
        CSharpCompilation Compilation, IReadOnlyDictionary<string, SyntaxTree> SyntaxTrees,
        CSharpCommandLineArguments Arguments)
    {
        public CSharpParseOptions ParseOptions => Arguments.ParseOptions;
    }
}

/// <summary>A semantic model associated with one source path and the SDK compiler owner that compiled it.</summary>
internal readonly record struct PathPolicySourceContext(string Path, string Owner, bool IsTest, SemanticModel Model);
