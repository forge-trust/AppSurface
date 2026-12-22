using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ForgeTrust.AppSurface.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Typed inputs for a path-policy comparison.</summary>
/// <param name="Repository">Checkout containing both commits.</param>
/// <param name="Base">Target ref for a local comparison; exclusive with the event inputs.</param>
/// <param name="EventFile">Pull request event JSON; requires <paramref name="EventName"/>.</param>
/// <param name="EventName">Event name; only <c>pull_request</c> is supported.</param>
/// <param name="Dotnet">Absolute SDK host; null enables environment discovery.</param>
internal sealed record PathPolicyRequest(string Repository, string? Base = null, string? EventFile = null,
    string? EventName = null, string? Dotnet = null)
{
    /// <summary>Optional report producer or consumer. Omit for an in-process comparison.</summary>
    internal PathPolicyDistribution? Distribution { get; init; }
}

/// <summary>Groups the repository-specific inputs needed to scan one materialized path-policy snapshot.</summary>
/// <param name="Repository">Checkout containing the snapshot and historical fixture baseline.</param>
/// <param name="Commit">Exact commit represented by this snapshot.</param>
/// <param name="CompatibilityRunnerRoot">Materialized head containing the compatibility runner and Docs overlay.</param>
/// <param name="Root">Materialized root for this snapshot.</param>
/// <param name="Paths">Repository-relative sources whose compiler contexts are requested.</param>
/// <param name="RequiredPaths">Sources that must resolve to a compiler context before the scan can pass.</param>
/// <param name="ExpandOwners">Project or file-based entry paths whose complete compile sets are included.</param>
/// <param name="Scratch">Run-owned scratch directory for compiler outputs and logs.</param>
/// <param name="Label">Progress label identifying this snapshot, such as <c>head</c> or <c>base</c>.</param>
/// <param name="LateSourceCandidates">Paths eligible for nearest-project discovery. Null uses all requested paths.</param>
internal sealed record PathPolicyScanSnapshot(
    string Repository,
    string Commit,
    string CompatibilityRunnerRoot,
    string Root,
    IReadOnlyCollection<string> Paths,
    IReadOnlyCollection<string> RequiredPaths,
    IReadOnlyCollection<string> ExpandOwners,
    string Scratch,
    string Label,
    IReadOnlyCollection<string>? LateSourceCandidates = null);

/// <summary>Compares filesystem construction occurrences in two pinned repository snapshots.</summary>
internal static partial class PathPolicyVerifier
{
    private const string ReleaseConfiguration = "Release";
    /// <summary>Configuration order shared by local scans, distributed assignments and report verification.</summary>
    internal static IReadOnlyList<string> Configurations { get; } = [ReleaseConfiguration, "Debug"];

    /// <summary>Runs the same committed comparison for an event or a local target ref.</summary>
    /// <param name="request">Checkout and exactly one comparison source.</param>
    /// <param name="cancellationToken">Cancels Git, restore and analysis work.</param>
    /// <returns>0 when the policy passes or 1 when a violation is reported.</returns>
    internal static async Task<int> RunAsync(PathPolicyRequest request, CancellationToken cancellationToken)
    {
        var (repository, dotnet, range) = await ResolveComparisonAsync(request, cancellationToken);
        ValidationConsole.Out.WriteLine($"C# path policy: {range.BaseCommit}..{range.HeadCommit}");
        var scanClock = Stopwatch.StartNew();
        void ReportProgress(string message) => ValidationConsole.Out.WriteLine(
            FormattableString.Invariant($"C# path policy progress (+{scanClock.Elapsed.TotalSeconds:F1}s): {message}"));

        var session = new ScanSession(range, request.Distribution, dotnet, ReportProgress);
        ReportProgress("reading source trees and expanding affected paths");
        var headTree = await RepositoryGitChanges.ReadPathPolicyTreeAsync(repository, range.HeadCommit, cancellationToken);
        var baseTree = range.HeadCommit == range.BaseCommit ? headTree
            : await RepositoryGitChanges.ReadPathPolicyTreeAsync(repository, range.BaseCommit, cancellationToken);
        var headFiles = headTree.Files;
        var exceptions = PathPolicyExceptions.Parse(await RepositoryGitChanges.ReadPathPolicyBlobAsync(
            repository, headTree.Commit, PathPolicyExceptions.RepositoryPath, cancellationToken));

        var directlyChangedSources = range.Paths.Select(path => path.Path)
            .Where(path => IsSource(path) && headFiles.ContainsKey(path)).ToArray();
        var requiredPaths = directlyChangedSources.Concat(exceptions.Entries.Select(entry => entry.Path))
            .ToHashSet(StringComparer.Ordinal);
        var (discoveredSources, changedOwners, partialTypes) = await ExpandAffectedSourcesAsync(
            repository, range, headTree, baseTree, dotnet, cancellationToken);
        var pathsToCompare = directlyChangedSources.Concat(discoveredSources).ToHashSet(StringComparer.Ordinal);
        var headOwners = changedOwners.Where(headFiles.ContainsKey).ToHashSet(StringComparer.Ordinal);

        foreach (var path in requiredPaths)
            if (!headFiles.ContainsKey(path) || !IsSource(path))
                throw new InvalidOperationException($"Path policy exception refers to a missing C# source '{path}'.");

        if (request.Distribution is null && pathsToCompare.Count == 0 && requiredPaths.Count == 0 && headOwners.Count == 0 && partialTypes.Count == 0)
        {
            await VerifyHeadAsync(repository, range.HeadCommit, cancellationToken);
            ValidationConsole.Out.WriteLine("C# path policy passed with no affected source or exception entries.");
            return 0;
        }

        return await PathPolicyScratch.RunAsync("appsurface-path-policy-", async temporary =>
        {
            // The SDK and its children must agree on absolute paths even when the OS temp
            // root has a symbolic-link ancestor, as it does on macOS.
            var scratch = PathUtils.ResolvePhysicalDirectory(temporary);
            var headRoot = PathUtils.PathUnder(scratch, "head");
            var headArtifacts = Directory.CreateDirectory(PathUtils.PathUnder(scratch, "head-context")).FullName;
            ReportProgress("materializing head snapshots");
            await MaterializeSnapshotsAsync(repository, headTree, headRoot, scratch, cancellationToken);
            var compatibilityRunnerRoot = PathUtils.PathUnder(headRoot, ReleaseConfiguration);
            if (partialTypes.Count > 0)
                await AddPartialTypeSourcesAsync(compatibilityRunnerRoot, headFiles.Keys,
                    partialTypes, pathsToCompare, cancellationToken);
            // Use the real expansion, including indirect response inputs and changed global bindings.
            // A plan is only a scheduling decision. Every invocation recomputes the committed scope.
            if (request.Distribution is PathPolicyDistribution.Plan plan)
            {
                var broad = pathsToCompare.Count > 0 && headFiles.Keys.Where(IsSource).All(pathsToCompare.Contains);
                await VerifyHeadAsync(repository, range.HeadCommit, cancellationToken);
                await plan.WriteRouteAsync(broad, cancellationToken);
                return 0;
            }

            var matcher = new OccurrenceMatcher(repository, scratch, range, baseTree, headTree);
            if (request.Distribution is PathPolicyDistribution.Capture { Phase: "base" })
            {
                await ScanBaseAsync([]);
                return await CompleteCaptureAsync();
            }

            var (head, expandedHeadPaths) = await session.ScanAsync(
                snapshot: new PathPolicyScanSnapshot(
                    Repository: repository,
                    Commit: headTree.Commit,
                    CompatibilityRunnerRoot: compatibilityRunnerRoot,
                    Root: headRoot,
                    Paths: pathsToCompare.Concat(requiredPaths).Distinct(StringComparer.Ordinal).ToArray(),
                    RequiredPaths: requiredPaths,
                    ExpandOwners: headOwners,
                    Scratch: headArtifacts,
                    Label: "head",
                    LateSourceCandidates: requiredPaths),
                cancellationToken: cancellationToken);
            if (request.Distribution is PathPolicyDistribution.Capture { Phase: "head" })
                return await CompleteCaptureAsync();

            // A changed owner can rebind a linked source that was also requested to validate an exception.
            pathsToCompare.UnionWith(expandedHeadPaths);
            var files = head.Where(item => pathsToCompare.Contains(item.Path))
                .GroupBy(item => item.Path, StringComparer.Ordinal)
                .Select(file => (Findings: file, Comparison: matcher.FindBase(file.Key))).ToArray();
            var beforePaths = files.Select(file => file.Comparison?.BasePath).OfType<string>()
                .Distinct(StringComparer.Ordinal).ToArray();

            var before = await ScanBaseAsync(beforePaths);

            ReportProgress("verifying head, exceptions and occurrence matching");
            await VerifyHeadAsync(repository, range.HeadCommit, cancellationToken);

            var approved = ValidateExceptions(exceptions, head);
            var baseByPath = before.ToLookup(item => item.Path, StringComparer.Ordinal);
            var violations = new List<Occurrence>();
            foreach (var (findings, comparison) in files)
            {
                HashSet<Occurrence> matching = comparison is null || !baseByPath.Contains(comparison.BasePath)
                    ? []
                    : await matcher.PairAsync(comparison, baseByPath[comparison.BasePath], findings, cancellationToken);
                violations.AddRange(findings.Where(item => !matching.Contains(item) && !approved.Contains(item.BoundPosition)));
            }

            WriteViolations(violations);
            ReportProgress($"comparison completed with {violations.Count} violations");

            if (violations.Count > 0) return 1;
            ValidationConsole.Out.WriteLine("C# path policy passed.");
            return 0;

            async Task<List<Occurrence>> ScanBaseAsync(string[] requested)
            {
                // A distributed worker does not yet know which head paths have findings. Capture
                // every possible counterpart, respecting additions, copies, deletions and renames.
                // Only the exact original request can supply matches in the final comparison.
                var paths = request.Distribution is null ? requested : headFiles.Keys.Where(IsSource)
                    .Select(path => matcher.FindBase(path)?.BasePath).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
                if (range.BaseCommit == range.HeadCommit)
                    paths = [];
                if (request.Distribution is null && paths.Length == 0)
                    return [];

                var baseRoot = PathUtils.PathUnder(scratch, "base");
                var baseArtifacts = Directory.CreateDirectory(PathUtils.PathUnder(scratch, "base-context")).FullName;
                if (request.Distribution is not PathPolicyDistribution.Verify && paths.Length > 0)
                {
                    ReportProgress($"materializing base snapshots for {paths.Length} paths");
                    await MaterializeSnapshotsAsync(repository, baseTree, baseRoot, scratch, cancellationToken);
                }
                var (findings, _) = await session.ScanAsync(
                    snapshot: new PathPolicyScanSnapshot(
                        Repository: repository,
                        Commit: baseTree.Commit,
                        CompatibilityRunnerRoot: compatibilityRunnerRoot,
                        Root: baseRoot,
                        Paths: paths,
                        RequiredPaths: [],
                        ExpandOwners: [],
                        Scratch: baseArtifacts,
                        Label: "base"),
                    cancellationToken: cancellationToken,
                    requestedBase: request.Distribution is PathPolicyDistribution.Verify ? requested.ToHashSet(StringComparer.Ordinal) : null);
                return findings;
            }

            async Task<int> CompleteCaptureAsync()
            {
                await VerifyHeadAsync(repository, range.HeadCommit, cancellationToken);
                ReportProgress("capture complete. The comparison requires all reports and a successful verify phase.");
                return 0;
            }
        }).ConfigureAwait(false);
    }

    private static async Task<(string Repository, string Dotnet, RepositoryChangeSet Range)> ResolveComparisonAsync(
        PathPolicyRequest request, CancellationToken cancellationToken)
    {
        var repository = Path.GetFullPath(ValidationInputs.Required(request.Repository, "--repository"));
        var (_, target, eventFile, eventName, _) = request;
        if ((target is null && (eventFile is null || eventName != "pull_request")) ||
            (target is not null && (eventFile is not null || eventName is not null)))
            throw new ValidationUsageException("Choose --base <target-ref> or --event-file <event.json> --event-name pull_request.");

        var dotnet = DotnetHost.Resolve(request.Dotnet);
        var git = new RepositoryGitChanges();
        RepositoryChangeSet range;
        try
        {
            range = target is not null
                ? await git.CollectCommittedPathPolicyAsync(repository, target, cancellationToken)
                : await git.CollectPullRequestPathPolicyAsync(repository, Path.GetFullPath(eventFile!), cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException("Could not verify the PR merge base and head. Fetch the target ref and required Git history. " + exception.Message, exception);
        }

        return (repository, dotnet, range);
    }

    private static void WriteViolations(IReadOnlyCollection<Occurrence> violations)
    {
        foreach (var group in violations.GroupBy(item => (item.Position, item.ExceptionKey))
            .OrderBy(group => group.Key.Position.Path, StringComparer.Ordinal).ThenBy(group => group.Key.Position.Start)
            .ThenBy(group => group.Key.Position.Rule, StringComparer.Ordinal).ThenBy(group => group.Key.Position.SinkStart)
            .ThenBy(group => group.Key.ExceptionKey, StringComparer.Ordinal))
        {
            var finding = group.First();
            var guidance = group.GroupBy(Recommendation, StringComparer.Ordinal)
                .OrderBy(recommendation => recommendation.Key, StringComparer.Ordinal).ToArray();
            var header = $"Path policy: {SafeText(finding.Path)}:{finding.Line}:{finding.Column}: {SafeText(finding.Rule)}.";
            var related = finding.SinkLine is { } sinkLine ? $" Filesystem path argument at line {sinkLine}." : "";
            if (guidance.Length == 1)
            {
                var advice = guidance[0];
                ValidationConsole.Error.WriteLine($"{header} {SafeText(advice.Key)}{related} Owner: {OwnerLabels(advice)}.");
            }
            else
            {
                ValidationConsole.Error.WriteLine(header + related);
                foreach (var advice in guidance)
                    ValidationConsole.Error.WriteLine($"  {SafeText(advice.Key)} Owner: {OwnerLabels(advice)}.");
            }
            ValidationConsole.Error.WriteLine($"  For an intentional platform exception, use key {SafeText(finding.ExceptionKey)} " +
                $"and category {SafeText(finding.Rule)} in {PathPolicyExceptions.RepositoryPath}.");
        }
    }

    /// <summary>Keeps user-controlled diagnostic text on one ordinary output line.</summary>
    internal static string SafeText(string text) =>
        string.Concat(text.Take(1200).Select(character => char.IsControl(character) || character is '\u2028' or '\u2029' ? ' ' : character));

    private static bool IsSource(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static async Task VerifyHeadAsync(string repository, string head, CancellationToken cancellationToken)
    {
        var current = await RepositoryGitChanges.ReadIdentityAsync(repository, cancellationToken, "--no-replace-objects",
            "rev-parse", "--verify", "HEAD^{commit}");
        if (!string.Equals(current, head, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Checked-out HEAD changed while the path policy was running. Rerun from the new head.");
    }

    private static async Task<(HashSet<string> Sources, HashSet<string> Owners, HashSet<string> PartialTypes)> ExpandAffectedSourcesAsync(
        string repository, RepositoryChangeSet range, RepositoryTreeSnapshot headTree, RepositoryTreeSnapshot baseTree,
        string dotnet, CancellationToken cancellationToken)
    {
        var headFiles = headTree.Files;
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var owners = new HashSet<string>(StringComparer.Ordinal);
        var partialTypes = new HashSet<string>(StringComparer.Ordinal);
        var changed = range.Paths.SelectMany(change => change.PreviousPath is { } previous
            ? new[] { change.Path, previous } : new[] { change.Path }).ToHashSet(StringComparer.Ordinal);
        await AddIndirectResponseInputsAsync(repository, headTree, changed, cancellationToken);
        foreach (var path in changed)
        {
            if (Path.GetFileName(path) == "global.json" && baseTree.Files.ContainsKey(path) && headFiles.ContainsKey(path)
                && await PathPolicySdkSelection.IsUnchangedAsync(
                    await RepositoryGitChanges.ReadPathPolicyBlobBytesAsync(repository, baseTree.Commit, path, cancellationToken),
                    await RepositoryGitChanges.ReadPathPolicyBlobBytesAsync(repository, headTree.Commit, path, cancellationToken),
                    dotnet, cancellationToken))
            {
                // The same SDK compiles unchanged sources identically in both snapshots.
                ValidationConsole.Out.WriteLine($"SDK selection is unchanged by {SafeText(path)}; unchanged sources were not rescanned for it.");
                continue;
            }

            var (sourceScope, ownerScope) = ClassifyBuildInput(path);
            if (sourceScope != BuildScope.None)
            {
                sources.UnionWith(FilesInScope(headFiles.Keys, path, sourceScope).Where(IsSource));
                owners.UnionWith(FilesInScope(headFiles.Keys, path, ownerScope).Where(candidate =>
                    IsSource(candidate) || candidate.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)));
            }
            else if (IsSource(path))
                await AddDeclarationChangesAsync(path);
        }
        return (sources, owners, partialTypes);

        async Task AddDeclarationChangesAsync(string path)
        {
            var before = baseTree.Files.ContainsKey(path)
                ? await RepositoryGitChanges.ReadPathPolicyBlobAsync(repository, baseTree.Commit, path, cancellationToken) : "";
            var after = headFiles.ContainsKey(path)
                ? await RepositoryGitChanges.ReadPathPolicyBlobAsync(repository, headTree.Commit, path, cancellationToken) : "";
            if (PathPolicyCompilation.HasLeadingFileBasedDirective(SourceText.From(after).Lines.Select(line => line.ToString())))
                owners.Add(path);
            var previous = BindingDeclarations(before);
            var current = BindingDeclarations(after);
            if (!previous[string.Empty].SequenceEqual(current[string.Empty], StringComparer.Ordinal))
                sources.UnionWith(headFiles.Keys.Where(IsSource));
            foreach (var scope in previous.Select(group => group.Key).Union(current.Select(group => group.Key), StringComparer.Ordinal))
            {
                if (scope.Length > 0 && !previous[scope].SequenceEqual(current[scope], StringComparer.Ordinal))
                    partialTypes.Add(scope);
            }
        }
    }

    private static async Task AddIndirectResponseInputsAsync(string repository, RepositoryTreeSnapshot headTree,
        HashSet<string> changed, CancellationToken cancellationToken)
    {
        if (changed.Count == 0)
            return;

        // An @include can have any extension, nest further includes, or point outside its owner's directory.
        // Revisit only automatic files that could include others. Let the SDK resolve quoting and paths.
        var responseFiles = headTree.Files.Keys.Where(path =>
            ResponseFileScope(Path.GetFileName(path.AsSpan())) != BuildScope.None && !changed.Contains(path));
        foreach (var path in responseFiles)
        {
            var content = await RepositoryGitChanges.ReadPathPolicyBlobAsync(repository, headTree.Commit, path, cancellationToken);
            if (content.Contains('@'))
                changed.Add(path);
        }
    }

    private enum BuildScope { None, File, DirectoryOnly, Subtree, Repository }

    private static BuildScope ResponseFileScope(ReadOnlySpan<char> fileName)
    {
        if (fileName.Equals(PathPolicyBuildSettings.DirectoryResponseFile, StringComparison.OrdinalIgnoreCase))
            return BuildScope.Subtree;
        if (fileName.Equals(PathPolicyBuildSettings.ProjectResponseFile, StringComparison.OrdinalIgnoreCase))
            return BuildScope.DirectoryOnly;
        return BuildScope.None;
    }

    // Owners also bring in linked sources and file-based includes outside the source scope.
    private static (BuildScope Sources, BuildScope Owners) ClassifyBuildInput(string path)
    {
        // A change to the verifier itself can alter binding or matching in any owner.
        if (path.StartsWith("tools/ForgeTrust.AppSurface.Evidence.Validation/PathPolicy", StringComparison.Ordinal)
            && IsSource(path))
            return (BuildScope.Repository, BuildScope.Repository);

        var fileName = Path.GetFileName(path);
        var response = ResponseFileScope(fileName);
        if (response != BuildScope.None)
            return (response, response);

        // Projects can explicitly import directory build files from outside the conventional subtree.
        if (fileName is "Directory.Build.props" or "Directory.Build.targets" or "Directory.Packages.props")
            return (BuildScope.Repository, BuildScope.Subtree);

        var extension = Path.GetExtension(path);
        if (extension is ".proj" or ".projitems" or ".razor" or ".cshtml" or ".globalconfig" or ".props" or ".targets"
            || IsSource(path) && path.Contains(".Generators/", StringComparison.Ordinal))
            return (BuildScope.Repository, BuildScope.None);
        if (extension == ".csproj")
            return (BuildScope.Subtree, BuildScope.File);
        if (fileName is "global.json" or ".editorconfig" or "packages.lock.json" || extension is ".slnx" or ".sln"
            || fileName.Equals("nuget.config", StringComparison.OrdinalIgnoreCase))
            return (BuildScope.Subtree, BuildScope.None);
        return (BuildScope.None, BuildScope.None);
    }

    private static IEnumerable<string> FilesInScope(IEnumerable<string> files, string input, BuildScope scope)
    {
        if (scope == BuildScope.None) return [];
        if (scope == BuildScope.File) return [input];
        if (scope == BuildScope.Repository) return files;

        var prefix = input[..(input.LastIndexOf('/') + 1)];
        return files.Where(path => path.StartsWith(prefix, StringComparison.Ordinal)
            && (scope == BuildScope.Subtree || !path.AsSpan(prefix.Length).Contains('/')));
    }

    private static async Task MaterializeSnapshotsAsync(string repository, RepositoryTreeSnapshot snapshot,
        string root, string scratch, CancellationToken cancellationToken)
    {
        // Projects can place generated files outside the SDK's usual configuration-specific output directories.
        foreach (var configuration in Configurations)
        {
            await RepositoryGitChanges.MaterializePathPolicyTreeAsync(repository, snapshot,
                PathUtils.PathUnder(root, configuration), scratch, cancellationToken);
        }
    }

    private static async Task AddPartialTypeSourcesAsync(string headRoot, IEnumerable<string> paths,
        IReadOnlySet<string> partialTypes, HashSet<string> sources, CancellationToken cancellationToken)
    {
        foreach (var path in paths.Where(IsSource).Where(path => !sources.Contains(path)))
        {
            var text = await File.ReadAllTextAsync(PathUtils.PathUnder(headRoot, path.Split('/')), cancellationToken);
            var root = CSharpSyntaxTree.ParseText(text, cancellationToken: cancellationToken).GetRoot(cancellationToken);
            if (ContainsPartialType(root, partialTypes)
                || root.DescendantTrivia().Where(item => item.IsKind(SyntaxKind.DisabledTextTrivia))
                    .Any(item => ContainsPartialType(ParseDisabledText(item), partialTypes)))
                sources.Add(path);
        }
    }

    private static bool ContainsPartialType(SyntaxNode root, IReadOnlySet<string> partialTypes) =>
        root.DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Any(type => IsPartial(type) && partialTypes.Contains(PartialTypeName(type)));

    private static ILookup<string, string> BindingDeclarations(string text)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetRoot();
        var trivia = root.DescendantTrivia().ToArray();
        var directives = trivia.Select(item => item.GetStructure())
            .Where(item => item is ConditionalDirectiveTriviaSyntax or DefineDirectiveTriviaSyntax or UndefDirectiveTriviaSyntax)
            .Select(item => PathPolicySyntaxIdentity.ExactTokens(item!)).ToArray();
        var active = ReadBindingDeclarations(root).Select(item => (item.Scope, Signature: "active|" + item.Signature));
        var inactive = trivia.Where(item => item.IsKind(SyntaxKind.DisabledTextTrivia))
            .SelectMany(ReadInactiveBindingDeclarations).Select(item => (item.Scope, Signature: "inactive|" + item.Signature));
        return active.Concat(inactive).GroupBy(item => item.Scope, StringComparer.Ordinal)
            .SelectMany(group => group.Select(item => item.Signature).Concat(directives)
                .Select(signature => (Scope: group.Key, Signature: signature)))
            .ToLookup(item => item.Scope, item => item.Signature, StringComparer.Ordinal);
    }

    private static IEnumerable<(string Scope, string Signature)> ReadInactiveBindingDeclarations(SyntaxTrivia trivia)
    {
        foreach (var item in ReadBindingDeclarations(ParseDisabledText(trivia)))
            yield return item;

        // A disabled fragment inside a partial body may consist of bare member declarations.
        var enclosingType = trivia.Token.Parent?.AncestorsAndSelf().OfType<TypeDeclarationSyntax>()
            .FirstOrDefault(type => type.Span.Contains(trivia.Span));
        if (enclosingType is not null && IsPartial(enclosingType))
        {
            var fragment = CSharpSyntaxTree.ParseText("partial class Fragment {\n" + trivia.ToFullString() + "\n}")
                .GetCompilationUnitRoot();
            var wrapper = fragment.Members.OfType<ClassDeclarationSyntax>().First();
            var scope = PartialTypeName(enclosingType);
            // Nested declarations were handled by the standalone parse above.
            foreach (var member in wrapper.DescendantNodes(node => node == wrapper || node is not BaseTypeDeclarationSyntax))
                if (IsPathBindingName(MemberIdentifier(member)))
                    yield return (scope, PathPolicySyntaxIdentity.ExactTokens(member));
        }
    }

    private static SyntaxNode ParseDisabledText(SyntaxTrivia trivia) =>
        CSharpSyntaxTree.ParseText(trivia.ToFullString()).GetRoot();

    private static bool IsPartial(TypeDeclarationSyntax type) => type.Modifiers.Any(SyntaxKind.PartialKeyword);

    private static bool IsPathBindingName(SyntaxToken token) => token.ValueText is "Path" or "File" or "Directory";

    private static SyntaxToken MemberIdentifier(SyntaxNode member) => member switch
    {
        PropertyDeclarationSyntax property => property.Identifier,
        EventDeclarationSyntax @event => @event.Identifier,
        MethodDeclarationSyntax method => method.Identifier,
        VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } field => field.Identifier,
        ParameterSyntax { Parent.Parent: TypeDeclarationSyntax } parameter => parameter.Identifier,
        _ => default,
    };

    private static string PartialTypeName(TypeDeclarationSyntax type) =>
        string.Join(".", type.AncestorsAndSelf().Reverse().Select(node => node switch
        {
            BaseNamespaceDeclarationSyntax ns => string.Concat(ns.Name.DescendantTokens().Select(token => token.ValueText)),
            TypeDeclarationSyntax declaration => FormattableString.Invariant(
                $"{declaration.Identifier.ValueText}#{declaration.TypeParameterList?.Parameters.Count ?? 0}"),
            _ => ""
        }).Where(part => part.Length > 0));

    private static IEnumerable<(string Scope, string Signature)> ReadBindingDeclarations(SyntaxNode root)
    {
        foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                     .Where(item => item.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)))
            yield return (string.Empty, PathPolicySyntaxIdentity.ExactTokens(directive));

        // A type or a member in another partial declaration can change how an unchanged use binds.
        foreach (var declaration in root.DescendantNodes())
        {
            SyntaxToken name = declaration switch
            {
                BaseTypeDeclarationSyntax type => type.Identifier,
                DelegateDeclarationSyntax type => type.Identifier,
                _ => MemberIdentifier(declaration),
            };
            if (!IsPathBindingName(name))
                continue;

            if (declaration is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
            {
                var containingType = declaration.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                if (containingType is not null && IsPartial(containingType))
                    yield return (PartialTypeName(containingType), PathPolicySyntaxIdentity.ExactTokens(declaration));
                continue;
            }

            var enclosingNames = declaration.Ancestors().Select(ancestor => ancestor switch
            {
                BaseNamespaceDeclarationSyntax ns => PathPolicySyntaxIdentity.ExactTokens(ns.Name),
                BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
                _ => "",
            });
            yield return (string.Empty,
                string.Join("|", enclosingNames.Append(PathPolicySyntaxIdentity.ExactTokens(declaration))));
        }
    }

    /// <summary>Runs both snapshots with the same pinned comparison, SDK and distribution mode.</summary>
    private sealed class ScanSession(RepositoryChangeSet range, PathPolicyDistribution? distribution, string dotnet,
        Action<string> reportProgress)
    {
        /// <summary>Only local and verification phases combine findings. A capture publishes its assigned inputs.</summary>
        internal async Task<(List<Occurrence> Findings, HashSet<string> ExpandedPaths)> ScanAsync(
            PathPolicyScanSnapshot snapshot, CancellationToken cancellationToken, IReadOnlySet<string>? requestedBase = null)
        {
            ConfigurationScan[] scans;
            switch (distribution)
            {
                case null:
                    scans = await CaptureAsync(snapshot, null, cancellationToken);
                    break;
                case PathPolicyDistribution.Capture capture when capture.Phase == snapshot.Label:
                    scans = await CaptureAsync(snapshot, capture.Worker, cancellationToken);
                    await WriteReportAsync(capture, range, snapshot, scans, cancellationToken);
                    return ([], []);
                case PathPolicyDistribution.Verify verification:
                    scans = await ReadReportsAsync(verification, range, snapshot, cancellationToken);
                    break;
                default:
                    throw new InvalidOperationException($"The chosen phase cannot scan the {snapshot.Label} snapshot.");
            }

            return CombineScans(snapshot, scans, requestedBase);
        }

        private (List<Occurrence> Findings, HashSet<string> ExpandedPaths) CombineScans(
            PathPolicyScanSnapshot snapshot, ConfigurationScan[] scans, IReadOnlySet<string>? requestedBase)
        {
            // Nearest-project lookup is a fallback only within one configuration. Another partition
            // can own the same linked source, even when it contains no filesystem calls.
            var selected = scans.SelectMany(scan => scan.Sources).ToArray();
            if (requestedBase is not null)
            {
                reportProgress($"selecting base compiler contexts for {requestedBase.Count} paths");
                selected = SelectBaseSources(selected, requestedBase).ToArray();
            }
            var primary = selected.Where(source => !source.Fallback)
                .Select(source => (source.Path, source.Owner.Configuration)).ToHashSet();
            var sources = selected
                .Where(source => !source.Fallback || !primary.Contains((source.Path, source.Owner.Configuration))).ToArray();
            var coveredPaths = sources.Select(source => source.Path);
            var missing = snapshot.RequiredPaths.Except(coveredPaths, StringComparer.Ordinal).Order(StringComparer.Ordinal).FirstOrDefault();
            if (missing is not null)
                throw new InvalidOperationException($"Path policy could not obtain a C# context for '{missing}'. Verify its project, file-based entry point or fixture ownership.");
            return (sources.SelectMany(source => source.Findings).ToList(),
                sources.Where(source => source.Expanded).Select(source => source.Path).ToHashSet(StringComparer.Ordinal));
        }

        private async Task<ConfigurationScan[]> CaptureAsync(PathPolicyScanSnapshot snapshot, PathPolicyShard? worker,
            CancellationToken cancellationToken)
        {
            var docsTargets = PathUtils.PathUnder(snapshot.CompatibilityRunnerRoot, "tests", "fixtures", "DocsPathPolicyReferences.targets");
            var docsOverlayPath = File.Exists(docsTargets) ? docsTargets : null;
            return worker?.Configuration is { } configuration
                ? [await ScanConfigurationAsync(configuration, cancellationToken)]
                : await ScanConfigurationsAsync(ScanConfigurationAsync, cancellationToken);

            async Task<ConfigurationScan> ScanConfigurationAsync(string configuration, CancellationToken scanToken)
            {
                if (snapshot.Paths.Count == 0 && snapshot.ExpandOwners.Count == 0)
                    return new(configuration, []);
                void ReportConfiguration(string message) => reportProgress($"{snapshot.Label} {configuration}: {message}");

                ReportConfiguration($"loading compiler inputs for {snapshot.Paths.Count} paths");
                var sources = new List<SourceScan>();
                var configurationScratch = PathUtils.PathUnder(snapshot.Scratch, configuration);
                var projectSettings = new PathPolicyProjectSettings(docsOverlayPath, compatibilityInputs: token =>
                    PathPolicyCompatibilityInputs.PrepareAsync(snapshot.Repository, snapshot.CompatibilityRunnerRoot,
                        snapshot.Commit, configuration, configurationScratch, dotnet, token));
                var contexts = await PathPolicyCompilation.LoadAsync(
                    snapshotRoot: PathUtils.PathUnder(snapshot.Root, configuration),
                    sourcePaths: snapshot.Paths,
                    dotnet: dotnet,
                    scratch: configurationScratch,
                    cancellationToken: scanToken,
                    options: new PathPolicyCompilationOptions(
                        ExpandOwners: snapshot.ExpandOwners,
                        LateSourceCandidates: snapshot.LateSourceCandidates,
                        Configuration: configuration,
                        ProjectSettings: projectSettings,
                        ReportProgress: ReportConfiguration)
                    {
                        Shard = worker?.Group,
                        DeferBaseSelection = worker is not null && snapshot.Label == "base",
                    });
                ReportConfiguration($"scanning {contexts.Count} compiler contexts");
                foreach (var context in contexts)
                {
                    var expanded = context.ExpandedOwner || snapshot.ExpandOwners.Contains(context.Owner.EntryPath, StringComparer.Ordinal);
                    var result = context.HostedFindings ?? AnalyzeSource(context, scanToken);
                    sources.Add(new(context.Path, context.Owner, expanded, context.Fallback, context.LateBinding, result));
                }
                ReportConfiguration("scan complete");
                return new(configuration, sources);
            }
        }
    }

    /// <summary>Applies identical binding, control flow, helper selection and identities inside and outside the compiler.</summary>
    internal static List<Occurrence> AnalyzeSource(PathPolicySourceContext context, CancellationToken cancellationToken)
    {
        var result = new List<Occurrence>();
        // MSBuild decides whether this owner can use test helpers. The source role
        // further limits when its diagnostics can recommend a relative fixture path.
        var rootedHelper = context.IsTest ? PathHelper.TestPathUnder : PathHelper.ProductionPathUnder;
        var relativeHelper = context.IsTest && IsFixtureSource(context.Model)
            ? PathHelper.TestRelativePath : rootedHelper;
        foreach (var finding in PathPolicyRules.Scan(context.Model, cancellationToken))
        {
            var helper = finding.SupportsRelativeReplacement ? relativeHelper : rootedHelper;
            result.Add(Occurrence.Create(context, finding, helper, cancellationToken));
        }
        return result;
    }

    /// <summary>Projects an independent base capture onto the paths the ordinary comparison would request.</summary>
    private static IEnumerable<SourceScan> SelectBaseSources(IEnumerable<SourceScan> candidates, IReadOnlySet<string> requested)
    {
        foreach (var source in candidates)
        {
            if (!requested.Contains(source.Path))
                continue;
            var selection = source.LateBinding?.SelectOwner(requested);
            if (selection is null)
                yield return source;
            else if (selection != PathPolicyOwnerSelection.Excluded)
                yield return source with { Fallback = selection == PathPolicyOwnerSelection.Fallback };
        }
    }

    /// <summary>Runs isolated configuration scans concurrently and joins both before snapshot cleanup.</summary>
    /// <typeparam name="T">The findings and source coverage produced by one configuration.</typeparam>
    /// <param name="scan">Scans a configuration using the supplied token for SDK work and analysis.
    /// Return ordinary policy violations as results. Throw only when the scan cannot complete.</param>
    /// <param name="cancellationToken">Caller cancellation, shared by both scans.</param>
    /// <returns>Results in configuration order. A failed scan cancels its peer and propagates the failure after both settle.</returns>
    /// <remarks>A filesystem error in a peer interrupted by the other scan is reported separately.
    /// An independent filesystem failure still fails the scan.</remarks>
    internal static async Task<T[]> ScanConfigurationsAsync<T>(Func<string, CancellationToken, Task<T>> scan,
        CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        return await Task.WhenAll(Configurations.Select(async configuration =>
        {
            try
            {
                lifetime.Token.ThrowIfCancellationRequested();
                return await scan(configuration, lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                && error is IOException or UnauthorizedAccessException)
            {
                // Task.WhenAll can surface the interrupted build's file error ahead of the compiler
                // failure that stopped it. Keep this scan cancelled and retain its diagnostic.
                RepositoryEvidenceOutputMessages.ReportFileFailure(
                    $"Path policy {configuration} scan interrupted: {SafeText(error.Message)}");
                throw new OperationCanceledException("Scan cancelled by the other configuration.", error, lifetime.Token);
            }
            catch
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                throw;
            }
        })).ConfigureAwait(false);
    }

    private static (string? DeclarationId, string NestedSymbolName) FindContainingMember(
        SemanticModel model, SyntaxNode source, CancellationToken cancellationToken)
    {
        var symbol = model.GetEnclosingSymbol(source.SpanStart, cancellationToken);
        for (var enclosing = symbol; enclosing is not null; enclosing = enclosing.ContainingSymbol)
        {
            if (enclosing.GetDocumentationCommentId() is { } id)
                return (id, SymbolEqualityComparer.Default.Equals(enclosing, symbol) ? "" : symbol?.Name ?? "");
        }
        return (null, "");
    }

    private static HashSet<BoundPosition> ValidateExceptions(PathPolicyExceptions exceptions, IEnumerable<Occurrence> occurrences)
    {
        var byKey = occurrences.SelectMany(item => item.ExceptionIdentities())
            .ToLookup(item => (item.Category, item.Key));
        var approved = new HashSet<BoundPosition>();
        foreach (var entry in exceptions.Entries)
        {
            var matches = byKey[(entry.Category, entry.Key)].Select(item => item.BoundPosition)
                .Where(item => item.Position.Path == entry.Path).Distinct().ToArray();
            if (matches.Select(item => item.Position).Distinct().Take(2).Count() != 1)
                throw new InvalidOperationException($"Path policy exception '{entry.Key}' is {(matches.Length == 0 ? "stale" : "ambiguous")}. Update or remove it in {PathPolicyExceptions.RepositoryPath}.");
            if (approved.Overlaps(matches))
                throw new InvalidOperationException($"Path policy exception '{entry.Key}' duplicates another exception for the same occurrence.");
            approved.UnionWith(matches);
        }
        return approved;
    }

    /// <summary>Identifies one source across both snapshots. Equal blob IDs allow pairing without a line diff.</summary>
    private sealed record SourceComparison(string BasePath, string HeadPath, bool UnchangedText);

    /// <summary>Applies the same rename map to source paths and compiler owners for a single comparison.</summary>
    /// <remarks>Pair files sequentially because line diffs reuse the verification's scratch files.</remarks>
    private sealed class OccurrenceMatcher(string repository, string scratch, RepositoryChangeSet range,
        RepositoryTreeSnapshot baseTree, RepositoryTreeSnapshot headTree)
    {
        private readonly Dictionary<string, string> _renamed = range.Paths.Where(path => path.Kind == "renamed" && path.PreviousPath is not null)
            .ToDictionary(path => path.Path, path => path.PreviousPath!, StringComparer.Ordinal);
        private readonly HashSet<string> _added = range.Paths.Where(path => path.Kind is "added" or "copied")
            .Select(path => path.Path).ToHashSet(StringComparer.Ordinal);

        /// <summary>Finds the prior C# source. New files and copies cannot inherit existing findings.</summary>
        internal SourceComparison? FindBase(string headPath)
        {
            var basePath = _renamed.GetValueOrDefault(headPath, headPath);
            if (_added.Contains(headPath) || !IsSource(basePath) || !baseTree.Files.TryGetValue(basePath, out var blob))
                return null;

            return new(basePath, headPath, blob.ObjectId == headTree.Files[headPath].ObjectId);
        }

        /// <summary>Matches existing findings by owner and location. Reads line changes only for plausible matches.</summary>
        internal async Task<HashSet<Occurrence>> PairAsync(SourceComparison file, IEnumerable<Occurrence> before,
            IEnumerable<Occurrence> after, CancellationToken cancellationToken)
        {
            var result = new HashSet<Occurrence>();
            var baseGroups = before.ToLookup(item => (item.Owner, item.PairingKey));
            IReadOnlyList<Hunk>? hunks = file.UnchangedText ? [] : null;
            foreach (var current in after.GroupBy(item => (Owner: BaseOwner(item.Owner), item.PairingKey)))
            {
                var old = baseGroups[current.Key].ToList();
                if (old.Count == 0) continue;
                var pending = current.ToList();
                var repeated = old.Count > 1 || pending.Count > 1;
                hunks ??= await ReadHunksAsync(file, cancellationToken);
                foreach (var item in pending.ToArray())
                {
                    var mapped = MapLine(item.Line, hunks);
                    if (mapped is null) continue;
                    var sinkMapped = item.SinkLine is { } sink ? MapLine(sink, hunks) : null;
                    var sameLine = old.Where(candidate => candidate.Site == item.Site && candidate.Line == mapped && candidate.Column == item.Column &&
                        candidate.SinkLine == sinkMapped).Take(2).ToArray();
                    if (sameLine.Length != 1) continue;
                    old.Remove(sameLine[0]);
                    pending.Remove(item);
                    result.Add(item);
                }

                foreach (var currentAnchor in pending.GroupBy(item => (item.Anchor, item.Site))
                    .Where(group => group.Count() == 1).ToArray())
                {
                    var anchored = old.Where(item => (item.Anchor, item.Site) == currentAnchor.Key).Take(2).ToArray();
                    if (anchored.Length != 1) continue;
                    var item = currentAnchor.Single();
                    if (!repeated && (!Corresponds(anchored[0].Line, item.Line, hunks)
                        || !Corresponds(anchored[0].SinkLine, item.SinkLine, hunks)))
                        continue;
                    old.Remove(anchored[0]);
                    pending.Remove(item);
                    result.Add(item);
                }
                if (!repeated && old.Count == 1 && pending.Count == 1 && old[0].Site == pending[0].Site
                    && Corresponds(old[0].Line, pending[0].Line, hunks)
                    && Corresponds(old[0].SinkLine, pending[0].SinkLine, hunks))
                    result.Add(pending[0]);
                if (repeated && old.Count > 0 && pending.Count > 0)
                    throw new InvalidOperationException($"C# path policy could not match repeated occurrences in '{file.HeadPath}' near line {pending[0].Line}. Separate the edits or make the expression's owning statement distinct.");
            }
            return result;
        }

        private PathPolicyOwner BaseOwner(PathPolicyOwner owner)
            => _renamed.TryGetValue(owner.EntryPath, out var previous) ? owner with { EntryPath = previous } : owner;

        private async Task<IReadOnlyList<Hunk>> ReadHunksAsync(SourceComparison file, CancellationToken cancellationToken)
        {
            var beforePath = PathUtils.PathUnder(scratch, "pairing-before.txt");
            var afterPath = PathUtils.PathUnder(scratch, "pairing-after.txt");
            await WriteComparisonTextAsync(baseTree.Commit, file.BasePath, beforePath);
            await WriteComparisonTextAsync(headTree.Commit, file.HeadPath, afterPath);
            var diff = await RepositoryGitChanges.DiffPathPolicyLinesAsync(scratch, beforePath, afterPath, cancellationToken);
            return diff.Split('\n').Select(line => HunkHeader().Match(line)).Where(match => match.Success)
                .Select(match => new Hunk(Number(match, 1, 0), Number(match, 2, 1), Number(match, 3, 0), Number(match, 4, 1))).ToArray();

            async Task WriteComparisonTextAsync(string commit, string path, string destination)
            {
                var text = await RepositoryGitChanges.ReadPathPolicyBlobAsync(repository, commit, path, cancellationToken);
                // Use the same line boundaries as Roslyn's source positions before taking Git's line diff.
                var lines = SourceText.From(text).Lines.Select(line => line.ToString());
                await File.WriteAllTextAsync(destination, string.Join('\n', lines), cancellationToken);
            }
        }
    }

    private static bool Corresponds(int? before, int? after, IReadOnlyList<Hunk> hunks)
    {
        if (after is null)
            return before is null;
        if (MapLine(after.Value, hunks) == before && before is not null)
            return true;
        return hunks.Any(hunk =>
            before >= hunk.OldStart && before < hunk.OldStart + hunk.OldCount
            && after >= hunk.NewStart && after < hunk.NewStart + hunk.NewCount);
    }

    private static int Number(Match match, int group, int fallback) =>
        match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : fallback;

    private static int? MapLine(int line, IReadOnlyList<Hunk> hunks)
    {
        var offset = 0;
        foreach (var hunk in hunks)
        {
            var newUnchanged = hunk.NewStart + (hunk.NewCount == 0 ? 1 : 0);
            if (line < newUnchanged) break;
            if (line < newUnchanged + hunk.NewCount) return null;
            var oldUnchanged = hunk.OldStart + (hunk.OldCount == 0 ? 1 : 0);
            offset = oldUnchanged + hunk.OldCount - newUnchanged - hunk.NewCount;
        }
        return line + offset;
    }

    private static bool IsFixtureSource(SemanticModel model)
    {
        var path = model.SyntaxTree.FilePath.Replace('\\', '/');
        if (path.Contains("/tests/", StringComparison.OrdinalIgnoreCase)
            || path.Contains(".Tests/", StringComparison.OrdinalIgnoreCase))
            return true;

        var assemblyName = model.Compilation.AssemblyName ?? string.Empty;
        return assemblyName.Contains(".Tests", StringComparison.OrdinalIgnoreCase)
            || model.Compilation.ReferencedAssemblyNames.Any(reference =>
                reference.Name.Contains("xunit", StringComparison.OrdinalIgnoreCase)
                || reference.Name.Contains("nunit", StringComparison.OrdinalIgnoreCase)
                || reference.Name.Contains("mstest", StringComparison.OrdinalIgnoreCase));
    }

    private static string OwnerLabels(IEnumerable<Occurrence> occurrences) =>
        SafeText(string.Join(", ", occurrences.Select(item => item.Owner.ToString())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));

    private static string Recommendation(Occurrence occurrence)
    {
        const string testReference = " Reference tests/ForgeTrust.AppSurface.Testing if needed.";
        var (helper, preservedSegments, reference) = occurrence.Helper switch
        {
            PathHelper.TestRelativePath => ("TestPathUtils.RelativePath", "every relative segment", testReference),
            PathHelper.TestPathUnder => ("TestPathUtils.PathUnder", "the root and every child segment", testReference),
            _ => ("PathUtils.PathUnder", "the root and every child segment", " The helper is in ForgeTrust.AppSurface.Core."),
        };
        var segments = occurrence.Segments is { Count: > 0 } values ? $" ({string.Join(", ", values)})" : "";
        return $"Use {helper}, preserving {preservedSegments}{segments}.{reference}";
    }

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    private readonly record struct Hunk(int OldStart, int OldCount, int NewStart, int NewCount);
    /// <summary>Physical source and optional sink offsets used to pair exception entries.</summary>
    internal readonly record struct Position(string Path, int Start, int? SinkStart, string Rule);
    /// <summary>A position qualified by its bound framework overload.</summary>
    internal readonly record struct BoundPosition(Position Position, string ApiBinding);
    /// <summary>Syntax and binding identity for a finding and optional filesystem sink.</summary>
    internal readonly record struct OccurrenceAnchor(string Rule, PathPolicySyntaxIdentity Source,
        (string Tokens, string Statement)? Sink, string? SinkBinding);
    /// <summary>Member and token identities required to match an occurrence on the merge base.</summary>
    internal readonly record struct PairingKey(string Rule, string ApiBinding,
        (string? DeclarationId, string NestedSymbolName) ContainingMember, string SourceTokens, string? SinkTokens);
    /// <summary>Helper recommendation derived from the SDK test marker and bound source role.</summary>
    internal enum PathHelper { ProductionPathUnder, TestPathUnder, TestRelativePath }
    /// <summary>Serializable bound finding shared by compiler diagnostics and the local comparison.</summary>
    internal sealed record Occurrence(string Path, PathPolicyOwner Owner, PathHelper Helper, string ExceptionKey,
        string? CompatibilityKey, OccurrenceAnchor Anchor,
        PairingKey PairingKey, (string Source, string Sink) Site, int Start, int Line, int Column, int? SinkStart, int? SinkLine,
        IReadOnlyList<string>? Segments)
    {
        internal string Rule => PairingKey.Rule;
        internal Position Position => new(Path, Start, SinkStart, Rule);
        internal BoundPosition BoundPosition => new(Position, PairingKey.ApiBinding);

        /// <summary>Projects a bound finding into its diagnostic, exception, and merge-base comparison identities.</summary>
        internal static Occurrence Create(PathPolicySourceContext context, PathPolicyFinding finding, PathHelper helper,
            CancellationToken cancellationToken)
        {
            var sourceNode = finding.Source;
            var sinkNode = finding.Sink;
            var location = sourceNode.GetLocation().GetLineSpan().StartLinePosition;
            var source = PathPolicySyntaxIdentity.Create(sourceNode);
            (string Tokens, string Statement)? sink = sinkNode is null ? null : PathPolicySyntaxIdentity.Site(sinkNode);
            var sinkBinding = sink.HasValue ? finding.Binding : null;
            var key = PathPolicyExceptions.Key(finding.Rule, context.Path, source, sink, sinkBinding);
            var legacyKey = finding.Rule is "Path.Combine" or "Path.Join"
                ? PathPolicyExceptions.Key(PathPolicyExceptions.CompatibilityCategory, context.Path, source) : null;
            var anchor = new OccurrenceAnchor(finding.Rule, source, sink, sinkBinding);
            var pairingKey = new PairingKey(finding.Rule, finding.Binding,
                FindContainingMember(context.Model, sourceNode, cancellationToken),
                SourceTokens: PathPolicySyntaxIdentity.ExactTokens(sourceNode),
                SinkTokens: sinkNode is null ? null : PathPolicySyntaxIdentity.ExactTokens(sinkNode));
            var site = (PathPolicySyntaxIdentity.PairingSite(sourceNode),
                sinkNode is null ? "" : PathPolicySyntaxIdentity.PairingSite(sinkNode));
            return new(context.Path, context.Owner, helper, key, legacyKey, anchor, pairingKey, site,
                sourceNode.SpanStart, location.Line + 1, location.Character + 1,
                sinkNode?.SpanStart, sinkNode?.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                finding.Segments);
        }

        internal IEnumerable<(string Category, string Key, BoundPosition BoundPosition)> ExceptionIdentities()
        {
            yield return (Rule, ExceptionKey, BoundPosition);
            if (CompatibilityKey is not null)
                yield return (PathPolicyExceptions.CompatibilityCategory, CompatibilityKey, BoundPosition);
        }
    }
}
