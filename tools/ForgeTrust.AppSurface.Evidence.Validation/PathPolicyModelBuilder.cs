using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyCompilerPaths;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyProjectGraph;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Converts completed SDK captures into Roslyn models for one isolated snapshot.</summary>
/// <param name="snapshotRoot">Absolute root containing the checked-out compiler inputs.</param>
/// <param name="scratchRoot">Absolute root for this configuration's SDK outputs.</param>
/// <param name="committedSources">For a shared head build only, maps every tracked checkout source to its committed copy.</param>
internal sealed class PathPolicyModelBuilder(string snapshotRoot, string scratchRoot,
    IReadOnlyDictionary<string, string>? committedSources = null)
{
    /// <summary>Reconstructs one compilation after the SDK has finished writing its inputs.</summary>
    /// <param name="owner">Compiler entry point, framework and configuration for diagnostics and binding.</param>
    /// <param name="output">SDK response including the ordered compiler command line.</param>
    /// <param name="projectPath">Absolute project or script path used to resolve SDK-relative inputs.</param>
    /// <param name="cancellationToken">Cancels source reads.</param>
    /// <param name="batchReferences">Optional cache for one completed batch. A later build can replace an assembly at the same path.</param>
    /// <param name="analysis">Optional compiler report, possible authored inputs and whether staged fixtures require the owner's model.</param>
    /// <returns>Verified compiler findings when complete, otherwise a reconstructed compilation. Fixture owners retain a model in either case.</returns>
    internal async Task<CapturedProject> BuildAsync(PathPolicyOwner owner,
        CompilerCapture output, string projectPath, CancellationToken cancellationToken,
        Dictionary<(string Path, MetadataReferenceProperties Properties), MetadataReference>? batchReferences = null,
        (PathPolicyAnalyzerReport Report, IReadOnlySet<string> Candidates, bool NeedsFixtureModel)? analysis = null)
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
            projectPath, snapshotRoot, scratchRoot, ownerLabel);
        if (!Directory.Exists(generatedFilesDirectory))
            throw new DirectoryNotFoundException($"SDK did not create the compiler-generated source directory for '{ownerLabel}': '{generatedFilesDirectory}'.");

        // Linked SDK sources can be absolute or use '..'. ParseSyntaxTreesAsync checks the resolved roots.
        var compilerSourcePaths = parsedArguments.SourceFiles
            .Select(source => Path.GetFullPath(source.Path, projectDirectory))
            .Distinct(PathComparer)
            .ToArray();
        var generatedSources = Directory.EnumerateFiles(generatedFilesDirectory, "*.cs", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .OrderBy(path => path, PathComparer);
        var sourcePaths = compilerSourcePaths.Concat(generatedSources).Distinct(PathComparer).ToArray();
        var compilerInputs = compilerSourcePaths.ToHashSet(PathComparer);
        if (!MatchesCommittedInputs(output, compilerSourcePaths, cancellationToken))
            analysis = null;

        PathPolicyAnalyzerReport? accepted = null;
        if (analysis is { } hosted && hosted.Report.IsTest == output.IsTest && hosted.Report.Request.Owner == owner
            && compilerSourcePaths.Where(hosted.Candidates.Contains).All(path =>
                hosted.Report.Sources.ContainsKey(RelativePath(snapshotRoot, path))))
        {
            if (!hosted.NeedsFixtureModel)
            {
                ValidateInputs(output.NuGetPackageRoot, sourcePaths);
                return new AnalyzedProject(hosted.Report, compilerInputs);
            }
            accepted = hosted.Report;
        }

        // Parsing validates the same inputs and supplies symbols to separately compiled fixtures.
        var trees = await ParseSyntaxTreesAsync(output.NuGetPackageRoot, sourcePaths,
            parsedArguments, cancellationToken).ConfigureAwait(false);
        var compilation = CSharpCompilation.Create(parsedArguments.CompilationName ?? Hash(ownerLabel), trees,
            references, (CSharpCompilationOptions)parsedArguments.CompilationOptions);
        var sourceTreeMap = trees.ToDictionary(tree => Path.GetFullPath(tree.FilePath), tree => tree, PathComparer);
        var model = new LoadedProjectContext(owner, output.IsTest, compilation, sourceTreeMap, compilerInputs, parsedArguments);
        return accepted is null ? model : new AnalyzedProject(accepted, compilerInputs, model);
    }

    /// <summary>Rejects undeclared inputs and requests reconstruction when Git converted line endings.</summary>
    /// <remarks>Check every compiler argument, including sources omitted from the analyzer request.
    /// An ignored type can change symbol binding in a tracked file even if it has no path calls itself.</remarks>
    private bool MatchesCommittedInputs(CompilerCapture output, IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        if (committedSources is null)
            return true;

        var identical = true;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (committedSources.TryGetValue(path, out var committed))
            {
                var actual = File.ReadAllText(path);
                var expected = File.ReadAllText(committed);
                if (actual == expected)
                    continue;
                if (actual.Replace("\r\n", "\n", StringComparison.Ordinal) != expected.Replace("\r\n", "\n", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Compiler source differs from committed text: '{RelativePath(snapshotRoot, path)}'.");
                identical = false;
            }
            else if (IsContainedBy(snapshotRoot, path) && !output.GeneratedInputs.Contains(path, PathComparer)
                && !(Path.IsPathFullyQualified(output.NuGetPackageRoot) && IsContainedBy(output.NuGetPackageRoot, path)))
                throw new InvalidOperationException($"Compiler source is absent from the committed inventory and declared build outputs: '{RelativePath(snapshotRoot, path)}'.");
        }
        return identical;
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

    /// <summary>
    /// Checks a rooted reference directly. For a relative reference the compiler base wins,
    /// followed by the first matching -lib directory. Returns null if no file exists.
    /// </summary>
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

        // A compiler reference can traverse parent directories from either the base or a -lib directory.
        var baseCandidate = Path.GetFullPath(reference, baseDirectory);
        return File.Exists(baseCandidate) ? baseCandidate : SearchLibraries(reference, referenceDirectories);
    }

    // Keep the captured name off the common rooted path. Roslyn has already resolved the -lib directories.
    private static string? SearchLibraries(string reference, IReadOnlyList<string> directories)
        => directories.Select(directory => Path.GetFullPath(reference, directory)).FirstOrDefault(File.Exists);

    /// <summary>Parses compiler inputs or explicit fixtures with the owner's language and encoding settings.</summary>
    /// <param name="nugetPackageRoot">An absolute package root admits SDK package sources. Pass an empty string for fixtures.</param>
    /// <param name="compilePaths">Resolved source paths in compiler order.</param>
    /// <param name="arguments">Options from the owning compilation.</param>
    /// <param name="cancellationToken">Cancels source reads.</param>
    /// <returns>One syntax tree per input. Missing or out-of-bounds inputs fail the scan.</returns>
    internal async Task<IReadOnlyList<SyntaxTree>> ParseSyntaxTreesAsync(string nugetPackageRoot,
        IReadOnlyCollection<string> compilePaths, CSharpCommandLineArguments arguments,
        CancellationToken cancellationToken)
    {
        ValidateInputs(nugetPackageRoot, compilePaths);
        var trees = new List<SyntaxTree>(compilePaths.Count);
        foreach (var path in compilePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Preserve the compiler path for owner lookup, but take spans and token text from the same
            // Git blob as supplemental owners, including both ends of a source-to-sink finding.
            var input = committedSources?.GetValueOrDefault(path) ?? path;
            var source = await File.ReadAllTextAsync(input, cancellationToken).ConfigureAwait(false);
            var sourceText = SourceText.From(source, arguments.Encoding, arguments.ChecksumAlgorithm);
            trees.Add(CSharpSyntaxTree.ParseText(sourceText, arguments.ParseOptions, path));
        }

        return trees;
    }

    private void ValidateInputs(string nugetPackageRoot, IReadOnlyCollection<string> compilePaths)
    {
        // Some restored targets add package-owned sources to the real compile, such as the
        // Microsoft.NET.Test.Sdk entry point. Use them for binding, never as candidate files.
        var compilerRoots = new List<string> { snapshotRoot, scratchRoot };
        if (Path.IsPathFullyQualified(nugetPackageRoot))
            compilerRoots.Add(Path.GetFullPath(nugetPackageRoot));

        foreach (var path in compilePaths)
        {
            if (!compilerRoots.Any(root => IsContainedBy(root, path)))
                throw new InvalidOperationException($"Compiler source is outside this snapshot, scratch outputs, and restored packages: '{path}'.");
            if (!File.Exists(path))
                throw new FileNotFoundException($"SDK compiler input is missing from its snapshot or scratch output: '{path}'.", path);
        }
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
        // The SDK may supply an absolute output or a path outside the project but inside the snapshot.
        var generatedFilesDirectory = Path.GetFullPath(normalizedGeneratedFilesPath, projectDirectory);
        if (!IsContainedBy(snapshotRoot, generatedFilesDirectory) && !IsContainedBy(scratch, generatedFilesDirectory))
            throw new InvalidOperationException($"SDK compiler-generated source directory for '{owner}' is outside this snapshot and its scratch outputs: '{generatedFilesDirectory}'.");

        return generatedFilesDirectory;
    }
}

/// <summary>Compiler response shared by individual SDK builds and the batch capture task.</summary>
/// <param name="TargetFramework">Framework evaluated by the SDK.</param>
/// <param name="IsTest">Whether the owner is an MSBuild test project.</param>
/// <param name="CompilerArguments">Ordered arguments from CoreCompile, empty when compilation was skipped.</param>
/// <param name="CompilerGeneratedFilesOutputPath">Generated source directory as reported by the SDK.</param>
/// <param name="NuGetPackageRoot">Package cache root used by this build, when available.</param>
internal sealed record CompilerCapture(string TargetFramework, bool IsTest,
    IReadOnlyList<string> CompilerArguments,
    string CompilerGeneratedFilesOutputPath, string NuGetPackageRoot)
{
    /// <summary>Absolute C# outputs declared by MSBuild for validating shared checkout inputs.</summary>
    public string[] GeneratedInputs { get; init; } = [];

    /// <summary>Only an explicit true SDK marker makes the owner a test project in either capture mode.</summary>
    internal static bool ParseTestFlag(string value) => bool.TryParse(value, out var test) && test;
}

/// <summary>Compiler-confirmed ownership. All source selection uses the same command line regardless of scan mode.</summary>
internal abstract record CapturedProject(PathPolicyOwner Owner, bool IsTest, IReadOnlySet<string> CompilerSourcePaths)
{
    /// <summary>Original owner compilation for binding staged sources. Report-only captures omit it.</summary>
    internal abstract LoadedProjectContext? FixtureModel { get; }

    /// <summary>Returns the findings or the semantic model for one selected compiler input.</summary>
    internal abstract PathPolicySourceContext Source(string fullPath, string relativePath, bool expanded);
}

/// <summary>A captured compilation ready for source selection and explicit fixture binding.</summary>
/// <param name="Owner">Project or script and the SDK configuration that compiled it.</param>
/// <param name="IsTest">Whether the SDK classified the owner as a test project.</param>
/// <param name="Compilation">Roslyn compilation including generated sources.</param>
/// <param name="SyntaxTrees">Parsed trees keyed by absolute source path.</param>
/// <param name="CompilerSourcePaths">Paths on the compiler command line before adding generator output.</param>
/// <param name="Arguments">Parsed SDK arguments reused when binding explicit fixtures.</param>
internal sealed record LoadedProjectContext(PathPolicyOwner Owner, bool IsTest,
    CSharpCompilation Compilation, IReadOnlyDictionary<string, SyntaxTree> SyntaxTrees,
    IReadOnlySet<string> CompilerSourcePaths, CSharpCommandLineArguments Arguments)
    : CapturedProject(Owner, IsTest, CompilerSourcePaths)
{
    /// <inheritdoc />
    internal override LoadedProjectContext FixtureModel => this;

    /// <inheritdoc />
    internal override PathPolicySourceContext Source(string fullPath, string relativePath, bool expanded)
    {
        if (!SyntaxTrees.TryGetValue(fullPath, out var tree))
            throw new InvalidOperationException($"The SDK compiler inputs for '{Owner}' omitted selected source '{fullPath}'.");
        return new BoundSourceContext(relativePath, Owner, IsTest, Compilation.GetSemanticModel(tree), expanded);
    }
}
